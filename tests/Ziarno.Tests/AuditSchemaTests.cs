using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Activities;
using Ziarno.Agents;
using Ziarno.Audit;
using Ziarno.Budgets;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

#pragma warning disable ZIARNO008, ZIARNO009, ZIARNO010, ZIARNO026

namespace Ziarno.Tests;

/// <summary>
/// Schema 1 of the audit journal (Polish) must stay byte-for-byte the same, schema 2 (default) must be English.
/// Test data contains no Polish words, so any Polish word in the output comes from the library.
/// </summary>
public sealed partial class AuditSchemaTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly DateTimeOffset At = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly AiAuditContext Origin = new("t1", "u1", "s1")
    { Role = "buyer", SourceAddress = "192.0.2.1", ObjectId = "o1", DataClass = "internal" };

    // Schema 1 as written before schema 2 existed. <id>, <idN>, <time> and <call> stand for values that differ on each run.
    private static readonly string[] Schema1 =
    [
        Before("guardrail.triggered", "<idN>") + ""","wynik":"odmowa","operacja":"classify","filtr":"text_policy","regula":"r1","etap":"pre_call","dzialanie":"block","skrot_tresci":"sha256:2bb80d537b1da3e38bd30361aa855686bde0eacd7162fef6a25fe97bf527a25b"}""",
        Before("guardrail.triggered", "<idN>") + ""","wynik":"oznaczono","operacja":"classify","filtr":"text_policy","regula":"r2","etap":"post_call","dzialanie":"flag","skrot_tresci":"sha256:2bb80d537b1da3e38bd30361aa855686bde0eacd7162fef6a25fe97bf527a25b"}""",
        Before("guardrail.triggered", "<idN>") + ""","wynik":"odmowa","operacja":"classify","filtr":"text_policy","regula":"text_limit","etap":"pre_call","dzialanie":"block","skrot_prefiksu":"sha256:add93534eeb463800fe0ed0946048d33636dd2a014fab92e8a37f77ce98c740b"}""",
        Before("application.access.denied", "<idN>") + ""","wynik":"odmowa","operacja":"denied","kod":"content"}""",
        Before("limit.exceeded", "<idN>") + ""","wynik":"odmowa","operacja":"upload","kod":"queue_full"}""",
        Before("application.action.consent.issued", Hash) + ""","wynik":"zapisano","id_zgody":"consent-1","wersja_reguly":"p1","skrot_zadania":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","dzialanie":"wykonanie zatwierdzone","zatwierdzajacy":["u1","u2"]}""",
        Before("application.action.authorized", Hash) + ""","wynik":"dopuszczono","id_zgody":"consent-1","wersja_reguly":"p1","skrot_zadania":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","dzialanie":"automatyczne wykonanie","zatwierdzajacy":[]}""",
        Before("application.action.reconciled", Hash) + ""","wynik":"uzgodniono","id_zgody":"consent-1","wersja_reguly":"p1","skrot_zadania":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","dzialanie":"odczyt skutku","zatwierdzajacy":["u2"]}""",
        Before("guardrail.triggered", "op-1") + ""","wynik":"odrzucono","kod":"missing_source","regula":"missing_source","filtr":"output_validation","etap":"post_call"}""",
        Before("ai.anomaly", "<idN>") + ""","wynik":"przekroczono pr\u00F3g","regula":"r1","kod":"tool_calls","agent":"planner","narzedzie":"lookup","prog":2.5,"licznik":3,"mianownik":4,"okno_od":"2026-01-02T03:04:05+00:00","okno_do":"2026-01-02T04:04:05+00:00"}""",
        Before("application.dispatch.admitted", "op-9") + ""","wynik":"dopuszczono","operacja":"op-9","id_wywolania":"11111111111111111111111111111111","protokol":"chat","model":{"alias":"fast"}}""",
        Before("document.hidden_content", "o1") + ""","wynik":"fragment wy\u0142\u0105czony","regula":"white_text","polozenie":"page.2","skrot_tresci":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","strona":2,"liczba_fragmentow":5}""",
        Before("ai.switch.changed", "ai-switch-7") + ""","wynik":"w\u0142\u0105czono","rewizja_ustawien":7,"zakres_reguly":{"spolka":"t1","modul":"m1","funkcja":"f1","agent":"planner","rola":"buyer","zespol":"g1","kategoria":"c1"}}""",
        Before("ai.switch.changed", "ai-switch-8") + ""","wynik":"wy\u0142\u0105czono","rewizja_ustawien":8,"zakres_reguly":{"spolka":"t1"}}""",
        Before("budget.warning", "<idN>") + ""","zadanie":"summary","wynik":"Warn","kod":"BudgetWarning","po_odmowie_bramki":false}""",
        Before("budget.warning", "<idN>") + ""","wynik":"ostrze\u017Cenie","kod":"GatewayKeyNearLimit","model":{"alias":"fast","klasa_danych":"internal"},"wydano":8.5,"limit":10,"waluta":"USD"}""",
        Before("ai.call", "op-1") + ""","wynik":"sukces","zadanie":"summary","operacja":"chat","dostawca":"gateway","model_dostawcy":"vendor/model-1","model":{"alias":"fast","wersja":"rev-1","klasa_danych":"internal","tokeny_wejscie":120,"tokeny_wyjscie":30},"czas_ms":1500,"proby_http":2,"pochodzenie_tokenow":"Provider","koszt":0.0125,"waluta":"USD","proby":[{"id_klienta":"a1","klasa_danych":"internal","http":503,"wynik_nieznany":true},{"id_klienta":"a2","id_bramki":"gw-1","wdrozenie":"dep-1","klasa_danych":"internal","http":200,"wynik_nieznany":false,"zrodla_publikowane":[{"dokument":"doc-1","wersja":"7","rewizja":"11111111-1111-1111-1111-111111111111","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","strona":3}]}]}""",
        Before("ai.call", "<idN>") + ""","wynik":"blokada tre\u015Bci","zadanie":"summary","operacja":"chat","dostawca":"gateway","kod":"ContentFiltered","model":{"alias":"fast","klasa_danych":"internal","tokeny_wejscie":0,"tokeny_wyjscie":0},"czas_ms":0,"pochodzenie_tokenow":"Unknown"}""",
        Before("guardrail.triggered", "<idN>") + ""","wynik":"blokada tre\u015Bci","filtr":"litellm","regula":"pii","etap":"pre_call","id_zdarzenia_wywolania":"<call>"}""",
        Before("ai.call", "<idN>") + ""","wynik":"b\u0142\u0105d","zadanie":"summary","operacja":"chat","dostawca":"gateway","kod":"BudgetExceeded","model":{"alias":"fast","klasa_danych":"internal","tokeny_wejscie":0,"tokeny_wyjscie":0},"czas_ms":0,"pochodzenie_tokenow":"Unknown"}""",
        Before("budget.exceeded", "<idN>") + ""","wynik":"odmowa","kod":"BudgetExceeded","id_zdarzenia_wywolania":"<call>","dostawca":"gateway"}""",
        BeforeRun("agent.run") + ""","agent":"planner","wersja_przebiegu":4,"polecenie_ref":"run-1","wersja":"rev-1","kroki":[{"numer":1,"krok":"ModelTurn","czas":"2026-01-02T03:04:05+00:00","wykonuje":"model","model":{"alias":"fast","tokeny_wejscie":10,"tokeny_wyjscie":2},"narzedzia":[]},{"numer":2,"krok":"ToolCall","czas":"2026-01-02T03:04:05+00:00","wykonuje":"kod","narzedzia":[{"nazwa":"lookup","id_wywolania":"call-1"}]}],"zrodla":[{"dokument":"doc-1","strona":3,"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}],"filtry":["prompt-injection","guard-unavailable"],"wynik":{"status":"LimitExceeded","kroki":2,"kod":"MaxSteps"}}""",
        BeforeRun("limit.exceeded") + ""","wynik":"odmowa","kod":"MaxSteps","wersja_przebiegu":4}""",
        BeforeRun("agent.run") + ""","agent":"planner","wersja_przebiegu":5,"polecenie_ref":"run-1","kroki":[],"zrodla":[{"dokument":"doc-1","strona":3,"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}],"filtry":[],"wynik":{"status":"Failed","kroki":2,"kod":"ContextVerificationFailed"}}""",
        BeforeRun("application.access.denied") + ""","wynik":"odmowa","operacja":"planner","kod":"agent_step_authorization","wersja_przebiegu":5}""",
        """{"id":"<id>","wersja_schematu":1,"czas":"<time>","typ":"application.access.denied","spolka":"t1","uzytkownik":"u1","postepowanie":"s1","uruchomienie":"run-1","korelacja":"run-1","wynik":"odmowa","operacja":"Start","kod":"agent_run_authorization"}""",
        BeforeRun("approval.granted", "u2") + ""","wynik":"zatwierdzono","id_zgody":"ap-1","id_wywolania":"call-1","narzedzie":"pay"}""",
        BeforeRun("approval.rejected", "u2") + ""","wynik":"odrzucono","id_zgody":"ap-1","id_wywolania":"call-1","narzedzie":"pay"}""",
        BeforeTool("agent.tool.called") + ""","wynik":"b\u0142\u0105d po rozpocz\u0119ciu wywo\u0142ania","narzedzie":"pay","id_wywolania":"call-1","id_wykonania":"exec-1","wersja_przebiegu":4,"narzedzie_zapisu":true,"dziennik_narzedzia":true,"wynik_nieznany":true,"czas_ms":20}""",
        BeforeTool("guardrail.triggered") + ""","wynik":"wykryto","filtr":"prompt-injection","regula":"toolbox","dzialanie":"Warn","id_zdarzenia_wywolania":"<call>","narzedzie":"pay","id_wywolania":"call-1","prog":0.5}""",
        BeforeTool("agent.tool.called") + ""","wynik":"odmowa przed wywo\u0142aniem","narzedzie":"pay","id_wywolania":"call-1","id_wykonania":"exec-1","wersja_przebiegu":4,"narzedzie_zapisu":true,"czas_ms":20}""",
        BeforeTool("guardrail.triggered") + ""","wynik":"brak sprawdzenia","filtr":"prompt-injection","regula":"toolbox","dzialanie":"Allow","id_zdarzenia_wywolania":"<call>","narzedzie":"pay","id_wywolania":"call-1"}""",
        BeforeTool("agent.tool.called") + ""","wynik":"wywo\u0142anie zako\u0144czone","narzedzie":"pay","id_wywolania":"call-1","id_wykonania":"exec-1","wersja_przebiegu":4,"narzedzie_zapisu":false,"czas_ms":20}""",
    ];

    [Fact]
    public async Task Schema_1_stays_unchanged()
    {
        using (AiAuditSchema.Use(1))
        {
            var actual = Normalize(await CreateEventsAsync(), "czas");
            Assert.Equal(Schema1.Length, actual.Length);
            for (var index = 0; index < actual.Length; index++)
                Assert.Equal(Schema1[index], actual[index]);
        }
    }

    [Fact]
    public async Task Schema_2_has_no_Polish_names_or_values()
    {
        using var active = AiAuditSchema.Use(2);
        var events = await CreateEventsAsync();
        var actual = Normalize(events, "time");
        Assert.Equal(Schema1.Length, actual.Length);

        string[] same = ["id", "model", "alias", "agent", "status", "sha256", "limit"];
        var polishNames = new HashSet<string>(StringComparer.Ordinal);
        var polishOutcomes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var json in Schema1)
        {
            using var document = JsonDocument.Parse(json);
            polishNames.UnionWith(Names(document.RootElement));
            if (document.RootElement.GetProperty("wynik") is { ValueKind: JsonValueKind.String } outcome) polishOutcomes.Add(outcome.GetString()!);
        }
        polishNames.ExceptWith(same);
        polishOutcomes.Remove("Warn"); // The name of an enum member, the same in both schemas.

        for (var index = 0; index < events.Count; index++)
        {
            var document = events[index].Document;
            using var before = JsonDocument.Parse(Schema1[index]);
            Assert.Equal(2, document.GetProperty("schema_version").GetInt32());
            var names = Names(document).ToArray();
            Assert.Equal(Names(before.RootElement).Count(), names.Length);
            Assert.All(names, name =>
            {
                Assert.DoesNotContain(name, polishNames);
                Assert.Matches("^[a-z][a-z0-9_]*$", name);
            });
            Assert.DoesNotContain("\\u", actual[index], StringComparison.Ordinal);
            if (events[index].Type == "agent.run")
                Assert.Equal(JsonValueKind.Object, document.GetProperty("result").ValueKind);
            else
                Assert.DoesNotContain(document.GetProperty("outcome").GetString()!, polishOutcomes);
        }

        // One event of each shape in full, so that a rename in schema 2 does not go unnoticed.
        Assert.Contains("""{"id":"<id>","schema_version":2,"time":"<time>","type":"ai.call","tenant":"t1","user":"u1","scope":"s1","role":"buyer","address":"192.0.2.1","object":"o1","correlation":"op-1","outcome":"success","task":"summary","operation":"chat","provider":"gateway","provider_model":"vendor/model-1","model":{"alias":"fast","model_revision":"rev-1","data_class":"internal","input_tokens":120,"output_tokens":30},"duration_ms":1500,"http_attempts":2,"token_source":"Provider","cost":0.0125,"currency":"USD","attempts":[{"client_attempt_id":"a1","data_class":"internal","http_status":503,"outcome_unknown":true},{"client_attempt_id":"a2","gateway_call_id":"gw-1","deployment":"dep-1","data_class":"internal","http_status":200,"outcome_unknown":false,"published_sources":[{"document":"doc-1","version":"7","indexed_revision":"11111111-1111-1111-1111-111111111111","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","page":3}]}]}""", actual);
        Assert.Contains("""{"id":"<id>","schema_version":2,"time":"<time>","type":"agent.run","tenant":"t1","user":"u1","scope":"s1","run":"run-1","object":"o1","correlation":"run-1","agent":"planner","run_version":4,"request_ref":"run-1","model_revision":"rev-1","steps":[{"number":1,"kind":"ModelTurn","time":"2026-01-02T03:04:05+00:00","performed_by":"model","model":{"alias":"fast","input_tokens":10,"output_tokens":2},"tools":[]},{"number":2,"kind":"ToolCall","time":"2026-01-02T03:04:05+00:00","performed_by":"code","tools":[{"name":"lookup","call_id":"call-1"}]}],"sources":[{"document":"doc-1","page":3,"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}],"filters":["prompt-injection","guard-unavailable"],"result":{"status":"LimitExceeded","steps_completed":2,"code":"MaxSteps"}}""", actual);
        Assert.Contains("""{"id":"<id>","schema_version":2,"time":"<time>","type":"application.action.reconciled","tenant":"t1","user":"u1","scope":"s1","role":"buyer","address":"192.0.2.1","object":"o1","correlation":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","outcome":"reconciled","consent_id":"consent-1","policy_version":"p1","action_hash":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","action":"effect_lookup","approvers":["u2"]}""", actual);
    }

    [Theory]
    [InlineData(1, "wynik", "odmowa", "operacja", "zatwierdzanie-ai", "kolejkowanie-ai", "wykonanie-ai", "uzgodnienie-ai", "kontrola-tresci")]
    [InlineData(2, "outcome", "denied", "operation", "ai-approval", "ai-queueing", "ai-execution", "ai-reconciliation", "content-review")]
    public async Task Action_authorization_names_its_operations_in_the_active_schema(int schema, string outcome, string denied,
        string operation, string approval, string queueing, string execution, string reconciliation, string review)
    {
        using var active = AiAuditSchema.Use(schema);
        var ct = TestContext.Current.CancellationToken;
        var sink = new Sink();
        var policy = new AiActionPolicy("p1", ToolWriteMode.Suggest);
        var action = new AiActionEnvelope("t1", "s1", "a1", "1", "send", "u9", "x@example.invalid", "body"u8);
        var stranger = new AiAuditContext("t1", "u1", "other");
        var actor = new AiAuditContext("t1", "u1", "s1");
        var gate = new AiActionAuthorization(new byte[32]);
        var held = new AiActionAuthorization(new byte[32])
        { DisclosurePolicy = (_, _) => ValueTask.FromResult<(ConfidentialActionReview?, string?)>((null, null)) };
        var journal = new InMemoryToolExecutionJournal();
        ValueTask<AiActionPolicy> Policy(CancellationToken token) => ValueTask.FromResult(policy);
        ValueTask<bool> Yes(string user, CancellationToken token) => ValueTask.FromResult(true);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => gate.IssueAsync(action, policy, ["u1"], DateTimeOffset.UtcNow.AddHours(1), stranger, sink, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => gate.AuthorizeQueueAsync(action, "x", stranger, sink, Policy, Yes, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => gate.ExecuteAsync(action, "x", journal, stranger, sink, Policy, Yes,
            (_, _) => Task.FromResult(ToolStoredResult.Null), cancellationToken: ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => gate.ReconcileAsync(action, "x", journal, stranger, sink,
            (_, _) => ValueTask.FromResult(true), (_, _) => Task.FromResult<ToolStoredResult?>(null), ct));
        await Assert.ThrowsAnyAsync<UnauthorizedAccessException>(() => held.AuthorizeQueueAsync(action, "x", actor, sink, Policy, Yes, ct));

        Assert.All(sink.Events, item => Assert.Equal(denied, item.Document.GetProperty(outcome).GetString()));
        Assert.Equal([approval, queueing, execution, reconciliation, review],
            sink.Events.Select(item => item.Document.GetProperty(operation).GetString()!));
    }

    [Theory]
    [InlineData(1, "treść", "adresat", "nazwa załącznika:", "załącznik:", "niepełny odczyt", "odczyt-załącznika", "niepełny_odczyt", "nip")]
    [InlineData(2, "content", "recipient", "attachment-name:", "attachment:", "incomplete extraction", "attachment-extraction", "incomplete_extraction", "nip")]
    public void Confidentiality_review_names_sources_and_rules_in_the_active_schema(int schema, string content, string recipient,
        string attachmentName, string attachment, string incomplete, string rule, string kind, string taxKind)
    {
        using var active = AiAuditSchema.Use(schema);
        const string body = "ACME, 1234563218";
        const string to = "ACME";
        var bytes = "file"u8.ToArray();
        var names = new Dictionary<string, string> { ["n1"] = "ACME" };
        var taxIds = new Dictionary<string, string> { ["x1"] = "1234563218" };
        var amounts = new Dictionary<string, decimal>();
        var action = new AiActionEnvelope("t1", "s1", "a1", "1", "send", "u9", to, Encoding.UTF8.GetBytes(body),
            [AiActionAttachment.FromBytes("ACME", bytes)]);

        var review = ConfidentialActionReview.Check(action, Encoding.UTF8.GetBytes(body),
            new Dictionary<string, (ReadOnlyMemory<byte>, string?, bool)> { ["ACME"] = (bytes, null, false) }, names, taxIds, amounts);

        Assert.Equal(new HashSet<string> { content, recipient, attachmentName + "ACME", attachment + "ACME" }, review.Findings.Keys.ToHashSet());
        Assert.Equal(new ConfidentialTextFinding(rule, kind, 0, 0), Assert.Single(review.Findings[attachment + "ACME"]));
        Assert.Equal(["name", taxKind], review.Findings[content].Select(finding => finding.Kind));
        Assert.Equal(AiActionEnvelope.Digest("ziarno-confidential-action:1",
        [
            action.Sha256, content, Version(body), recipient, Version(to), attachmentName + "ACME", Version("ACME"),
            attachment + "ACME", incomplete,
        ]), review.Version);

        string Version(string text) => ConfidentialTextReview.Check(text, names, taxIds, amounts).Version;
    }

    [Fact]
    public void Polish_texts_do_not_change_the_audit_format()
    {
        using var polish = ZiarnoTexts.Use(ZiarnoLanguage.Polish);
        var document = AiAuditEvent.AccessDenied(new("tenant", "user", "scope"), "operation", "code").Document;
        Assert.Equal(2, document.GetProperty("schema_version").GetInt32());
        Assert.Equal("denied", document.GetProperty("outcome").GetString());
    }

    [Theory, InlineData(0), InlineData(3)]
    public void An_unknown_schema_is_a_configuration_error(int schema)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AiAuditSchema.Version = schema);

        var services = new ServiceCollection();
        services.AddZiarno(options => options.AuditSchema = schema);
        using var host = services.BuildServiceProvider();
        var error = Assert.Throws<OptionsValidationException>(() => host.GetRequiredService<IZiarno>());
        Assert.Contains("AuditSchema", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Values_from_the_application_are_not_translated()
    {
        using var active = AiAuditSchema.Use(1);
        var document = AiAuditEvent.AccessDenied(new("denied", "success", "code"), "content-review", "warning").Document;
        Assert.Equal("denied", document.GetProperty("spolka").GetString());
        Assert.Equal("success", document.GetProperty("uzytkownik").GetString());
        Assert.Equal("code", document.GetProperty("postepowanie").GetString());
        Assert.Equal("content-review", document.GetProperty("operacja").GetString());
        Assert.Equal("warning", document.GetProperty("kod").GetString());
    }

    private static async Task<IReadOnlyList<AiAuditEvent>> CreateEventsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var sink = new Sink();
        var events = sink.Events;
        events.Add(new TextGuard(_ => new("r1")).CheckInput("secret").ToAuditEvent(Origin, "classify")!);
        events.Add(new TextGuard(_ => new("r2", block: false)).CheckOutput("secret").ToAuditEvent(Origin, "classify")!);
        events.Add(new TextGuard(_ => null, maxChars: 3).CheckInput("secret").ToAuditEvent(Origin, "classify")!);
        events.Add(AiAuditEvent.AccessDenied(Origin, "denied", "content"));
        events.Add(AiAuditEvent.LimitExceeded(Origin, "upload", "queue_full"));
        events.Add(AiAuditEvent.ActionConsentIssued(Origin, Hash, "consent-1", new("p1", ToolWriteMode.Suggest), ["u1", "u2"]));
        events.Add(AiAuditEvent.ActionAuthorized(Origin, Hash, "consent-1", new("p1", ToolWriteMode.AutoExecute), []));
        events.Add(AiAuditEvent.ActionReconciled(Origin, Hash, "consent-1", new("p1", ToolWriteMode.Suggest), ["u2"]));
        using (new ZiarnoContext("t1", "u1") { Scope = "s1" }.Use())
        using (AiOperationScope.Begin("read", "op-1"))
            events.Add(AiAuditEvent.OutputRejected(Origin, AiAnomalyMetric.MissingSourceRate));
        events.Add(AiAuditEvent.Anomaly(Origin, new(new("r1", AiAnomalyMetric.ToolCalls, TimeSpan.FromHours(1), 2.5, 1, "planner", "lookup"),
            3, 4, At, At.AddHours(1), Guid.CreateVersion7(), true), At.AddMinutes(5)));
        events.Add(AiAuditEvent.DispatchAdmitted(Origin, "op-9", Guid.Parse("11111111-1111-1111-1111-111111111111"), "chat", "fast", At));
        events.Add(AiAuditEvent.DocumentHiddenContent(Origin, Hash, "white_text", "page.2", 2, 5));
        events.Add(AiAuditEvent.SwitchChanged(Origin, new("t1", "m1", "f1", "planner", "buyer", "g1", "c1"), true, 7));
        events.Add(AiAuditEvent.SwitchChanged(Origin, new("t1"), false, 8));

        var emitter = new AiAuditEmitter([sink], NullLogger<AiAuditEmitter>.Instance);
        await emitter.BudgetPolicyAsync(Origin, "summary", LiteLlmBudgetDecision.Warn, afterGateway: false);
        await emitter.BudgetKeyWarningAsync(Origin, "fast", "internal", 8.5m, 10m);

        var subject = new BudgetSubject("t1", "u1") { Scope = "s1" };
        using var payer = new ZiarnoContext("t1", "u1") { Scope = "s1" }.Use();
        using var origin = Origin.Use();
        var record = new LlmUsageRecord
        {
            Tenant = "t1", User = "u1", Task = "summary", Provider = "gateway", Model = "fast", Timestamp = At,
        };
        using (var knowledge = AiPublishedKnowledge.Use("t1", "s1", "question",
            [new("doc-1", 3, Hash) { PublishedVersion = "7", IndexedRevision = Guid.Parse("11111111-1111-1111-1111-111111111111") }]))
        {
            using var operation = AiOperationScope.Begin("read", "op-1");
            await emitter.ModelAsync(record with
            {
                AiOperation = AiOperationScope.Current, ProviderModelId = "vendor/model-1", InputTokens = 120, OutputTokens = 30,
                Duration = TimeSpan.FromMilliseconds(1500), ModelTransportAttempts = 2, TokenSource = UsageTokenSource.Provider,
                Cost = 0.0125m, Currency = "USD",
                LiteLlmCalls =
                [
                    new() { ClientAttemptId = "a1", DataClass = "internal", StatusCode = 503, OutcomeUnknown = true },
                    new()
                    {
                        ClientAttemptId = "a2", CallId = "gw-1", DeploymentId = "dep-1", DataClass = "internal", StatusCode = 200,
                        PinnedModelRevision = "rev-1", PublishedKnowledge = knowledge,
                    },
                ],
            }, subject);
        }
        await emitter.ModelAsync(record with
        { Success = false, Error = LlmErrorKind.ContentFiltered, AuditGuardrail = "pii", AuditGuardrailPhase = "pre_call" }, subject);
        await emitter.ModelAsync(record with { Success = false, Error = LlmErrorKind.BudgetExceeded }, subject);

        var run = new AgentRunRecord
        {
            RunId = "run-1", Tenant = "t1", User = "u1", Scope = "s1", RequestFingerprint = "f", TaskName = "planner", Version = 4,
            UpdatedAtUtc = At, Status = AgentRunStatus.LimitExceeded, LimitReason = AgentRunLimitReason.MaxSteps, StepsCompleted = 2,
            AuditOrigin = new("o1", [new("doc-1", 3, Hash)]), LiteLlmRevision = new("dep-1", "rev-1", Hash, "route"),
            GuardState = new(InjectionDetected: true, GuardFailed: true),
            Steps =
            [
                new(1, AgentRunStepKind.ModelTurn, At, ModelAlias: "fast", InputTokens: 10, OutputTokens: 2),
                new(2, AgentRunStepKind.ToolCall, At, ToolName: "lookup", CallId: "call-1"),
            ],
        };
        await emitter.RunAsync(run);
        await emitter.RunAsync(run with
        {
            Version = 5, Status = AgentRunStatus.Failed, LimitReason = AgentRunLimitReason.ContextVerificationFailed,
            LiteLlmRevision = null, GuardState = null, Steps = [],
        });
        await emitter.AgentAccessDeniedAsync(new("run-1", "t1", "u1", "s1", "planner", ToolWriteMode.Suggest, AgentRunAccessKind.Start));
        var approval = new AgentRunApproval("ap-1", "call-1", "pay", "{}", At, At.AddHours(1), true, null, At, "u2");
        await emitter.ApprovalAsync(run, approval);
        await emitter.ApprovalAsync(run, approval with { Approved = false });

        var tools = emitter.WrapTool(null, run, new("call-1", "pay", "{}"), "exec-1", new Toolbox());
        var call = new ToolAuditRecord("pay", true, "t1", "u1", ToolWriteMode.AutoExecute, "{}", null, false, "x", TimeSpan.FromMilliseconds(20), At);
        await tools.RecordAsync(call with { AuditInvocationStarted = true, AuditJournaled = true, InjectionDetected = true, InjectionThreshold = 0.5 }, ct);
        await tools.RecordAsync(call with { AuditInvocationStarted = false, GuardFailed = true }, ct);
        await tools.RecordAsync(call with { Writes = false, Success = true }, ct);
        return events;
    }

    private static string Before(string type, string correlation) =>
        """{"id":"<id>","wersja_schematu":1,"czas":"<time>","typ":"TYPE","spolka":"t1","uzytkownik":"u1","postepowanie":"s1","rola":"buyer","adres":"192.0.2.1","obiekt":"o1","korelacja":"CORRELATION" """
            .TrimEnd().Replace("TYPE", type, StringComparison.Ordinal).Replace("CORRELATION", correlation, StringComparison.Ordinal);

    private static string BeforeRun(string type, string user = "u1") =>
        """{"id":"<id>","wersja_schematu":1,"czas":"<time>","typ":"TYPE","spolka":"t1","uzytkownik":"USER","postepowanie":"s1","uruchomienie":"run-1","obiekt":"o1","korelacja":"run-1" """
            .TrimEnd().Replace("TYPE", type, StringComparison.Ordinal).Replace("USER", user, StringComparison.Ordinal);

    private static string BeforeTool(string type) =>
        """{"id":"<id>","wersja_schematu":1,"czas":"<time>","typ":"TYPE","spolka":"t1","uzytkownik":"u1","postepowanie":"s1","uruchomienie":"run-1","rola":"buyer","adres":"192.0.2.1","obiekt":"o1","korelacja":"run-1" """
            .TrimEnd().Replace("TYPE", type, StringComparison.Ordinal);

    private static string[] Normalize(IReadOnlyList<AiAuditEvent> events, string timeName) => [.. events.Select((item, index) =>
    {
        Assert.Equal(item.Timestamp, item.Document.GetProperty(timeName).GetDateTimeOffset());
        var json = item.Document.GetRawText().Replace(item.Id.ToString(), "<id>", StringComparison.Ordinal)
            .Replace(item.Id.ToString("N"), "<idN>", StringComparison.Ordinal);
        if (index > 0) json = json.Replace(events[index - 1].Id.ToString(), "<call>", StringComparison.Ordinal);
        return EventTime().Replace(json, "$1<time>\"", 1);
    })];

    private static IEnumerable<string> Names(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().SelectMany(property => Names(property.Value).Prepend(property.Name)),
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Names),
        _ => [],
    };

    [GeneratedRegex("""("(?:czas|time)":")[^"]+" """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex EventTime();

    private sealed class Sink : IAiAuditSink
    {
        public List<AiAuditEvent> Events { get; } = [];

        public ValueTask RecordAsync(AiAuditEvent auditEvent, CancellationToken cancellationToken)
        {
            Events.Add(auditEvent);
            return ValueTask.CompletedTask;
        }
    }
}
