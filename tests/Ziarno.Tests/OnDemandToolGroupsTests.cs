using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Providers;
using Ziarno.Tokens;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Tool groups loaded on demand (<see cref="ToolGroup"/>, <see cref="OnDemandToolCatalog"/>, <see cref="OnDemandToolSession"/>,
/// <see cref="Toolbox.ForGroups"/>), fully wired into the Ziarno tool loop.
/// </summary>
public sealed class OnDemandToolGroupsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Catalog_and_session_validate_groups_hide_unauthorized_ones_and_pass_the_strict_preflight()
    {
        // Validation of keys, descriptions and tool names, and immutability of InitialGroups.
        Assert.Throws<ArgumentException>(() => new ToolGroup("all", "Opis", ["t1"]));
        Assert.Throws<ArgumentException>(() => new ToolGroup("ALL", "Opis", ["t1"]));
        Assert.Throws<ArgumentException>(() => new ToolGroup("-bad", "Opis", ["t1"]));
        Assert.Throws<ArgumentException>(() => new ToolGroup("ok", "Linia\n2", ["t1"]));
        Assert.Throws<ArgumentException>(() => new ToolGroup("ok", "Linia\u20282", ["t1"]));
        Assert.Throws<ArgumentException>(() => new ToolGroup("ok", "Opis", []));
        Assert.Throws<ArgumentException>(() => new ToolGroup("ok", "Opis", [""]));
        Assert.Throws<ArgumentException>(() => new ToolGroup("ok", "Opis", [" read_doc "]));

        var readGroup = new ToolGroup("odczyt", "Odczyt dokumentów sprawy", ["read_doc", "list_docs"]);
        var writeGroup = new ToolGroup("zapis", "Tworzenie notatek i zmian", ["save_note"]);

        Assert.Throws<ArgumentException>(() => new OnDemandToolCatalog([readGroup, new ToolGroup("ODCZYT", "Duplikat", ["x"])]));
        Assert.Throws<ArgumentException>(() => new OnDemandToolCatalog([readGroup], new OnDemandToolOptions { DiscoveryToolName = "bad name" }));
        Assert.Throws<ArgumentException>(() => new OnDemandToolCatalog([readGroup], new OnDemandToolOptions { DiscoveryToolDescription = new string('a', 301) }));
        Assert.Throws<ArgumentException>(() => new OnDemandToolCatalog([readGroup], new OnDemandToolOptions { DiscoveryToolDescription = "x\u2029y" }));
        Assert.Throws<ArgumentException>(() => new OnDemandToolCatalog([new ToolGroup("g", "Opis", ["load_tool_group"])]));
        Assert.Throws<ArgumentException>(() => new OnDemandToolCatalog([readGroup], new OnDemandToolOptions { InitialGroups = ["nieistnieje"] }));

        // Defensive copy of InitialGroups: a later mutation of the caller's list does not affect the singleton catalog.
        var mutableInitial = new List<string> { "ODCZYT" };
        var catalog = new OnDemandToolCatalog(
            [readGroup, writeGroup],
            new OnDemandToolOptions { InitialGroups = mutableInitial });
        mutableInitial.Clear();
        mutableInitial.Add("nieistnieje");
        Assert.Equal(["odczyt"], catalog.Options.InitialGroups);

        var toolbox = new Toolbox()
            .Read(AIFunctionFactory.Create((string id) => $"doc:{id}", "read_doc", "Czyta dokument"))
            .Read(AIFunctionFactory.Create(() => "lista", "list_docs", "Lista dokumentów"))
            .Write(AIFunctionFactory.Create((string text) => $"zapisano:{text}", "save_note", "Zapisuje notatkę"));

        // ReadOnly mode: Toolbox.For removes save_note, so the "zapis" group has 0 authorized tools and disappears completely.
        var readOnlySession = toolbox.ForGroups(catalog, new ToolContext("firma-a", Mode: ToolWriteMode.ReadOnly));
        Assert.Single(readOnlySession.AvailableGroups);
        Assert.Equal("odczyt", readOnlySession.AvailableGroups[0].Key);
        Assert.False(readOnlySession.IsFiltered);
        Assert.True(readOnlySession.AllLoaded);
        Assert.Null(readOnlySession.DiscoveryTool);
        Assert.Equal("", readOnlySession.BuildInstructions());
        Assert.Equal(2, readOnlySession.AuthorizedToolCount);
        Assert.Equal(2, readOnlySession.OfferedToolCount);
        Assert.False(readOnlySession.TryLoadGroup("zapis", out var deniedMsg));
        Assert.Contains("Unknown or unavailable", deniedMsg, StringComparison.Ordinal);

        // AutoExecute mode: both groups are available; at the start only "odczyt" and load_tool_group are visible.
        var fullSession = toolbox.ForGroups(catalog, new ToolContext("firma-a", Mode: ToolWriteMode.AutoExecute));
        Assert.True(fullSession.IsFiltered);
        Assert.NotNull(fullSession.DiscoveryTool);
        Assert.Equal(3, fullSession.AuthorizedToolCount);
        Assert.Equal(2, fullSession.OfferedToolCount);
        Assert.Equal(["odczyt"], fullSession.LoadedGroups);
        var instructions = fullSession.BuildInstructions();
        Assert.Contains("load_tool_group", instructions, StringComparison.Ordinal);
        Assert.Contains("odczyt – Odczyt dokumentów sprawy", instructions, StringComparison.Ordinal);
        Assert.Contains("zapis – Tworzenie notatek i zmian", instructions, StringComparison.Ordinal);

        // Invalid arguments of DiscoveryTool.InvokeAsync (no exception, sanitized and truncated).
        var missingArgs = (await fullSession.DiscoveryTool!.InvokeAsync(new AIFunctionArguments(), Ct))?.ToString();
        Assert.Contains("Unknown or unavailable", missingArgs, StringComparison.Ordinal);
        var extraArg = (await fullSession.DiscoveryTool.InvokeAsync(new AIFunctionArguments { ["group"] = "zapis", ["evil\nkey"] = "1" }, Ct))?.ToString();
        Assert.Contains("unknown parameter", extraArg, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", extraArg, StringComparison.Ordinal);
        var wrongType = (await fullSession.DiscoveryTool.InvokeAsync(new AIFunctionArguments { ["group"] = 123 }, Ct))?.ToString();
        Assert.Contains("must be text", wrongType, StringComparison.Ordinal);
        var hugeUnknown = (await fullSession.DiscoveryTool.InvokeAsync(new AIFunctionArguments { ["group"] = new string('x', 200) }, Ct))?.ToString();
        Assert.Contains("…", hugeUnknown, StringComparison.Ordinal);

        // JsonValue (JsonNode) support and case insensitivity in TryLoadGroup (canonical key "zapis").
        var loadedByNode = (await fullSession.DiscoveryTool.InvokeAsync(new AIFunctionArguments { ["group"] = JsonValue.Create("ZAPIS") }, Ct))?.ToString();
        Assert.Contains("zapis", loadedByNode, StringComparison.Ordinal);
        Assert.Contains("zapis", fullSession.LoadedGroups);

        // The load_tool_group tool passes the offline strict preflight for both OpenAI and Anthropic without remarks.
        var freshForPreflight = toolbox.ForGroups(catalog, new ToolContext("firma-a", Mode: ToolWriteMode.AutoExecute));
        var offered = freshForPreflight.OfferedTools();
        Assert.Equal(["read_doc", "list_docs", "load_tool_group"], offered.Select(t => t.Name));
        var openaiReport = ToolCatalogPreflight.Analyze(offered, new ToolCatalogPreflightOptions { Profile = StrictProviderProfile.OpenAI });
        var anthropicReport = ToolCatalogPreflight.Analyze(offered, new ToolCatalogPreflightOptions { Profile = StrictProviderProfile.Anthropic });
        Assert.True(openaiReport.IsClean);
        Assert.True(anthropicReport.IsClean);
        Assert.Equal(3, openaiReport.StrictToolsCount);
        Assert.Equal(3, anthropicReport.StrictToolsCount);

        // Apply() of a ReadOnly session (!IsFiltered) on options from an earlier write session removes the old OptionKey and keeps HostedWebSearchTool.
        var webSearch = new HostedWebSearchTool();
        var appliedWrite = freshForPreflight.Apply(new ChatOptions { Tools = [webSearch] });
        Assert.Contains(webSearch, appliedWrite.Tools!);
        Assert.NotNull(OnDemandToolSession.From(appliedWrite));

        var appliedReadOnly = readOnlySession.Apply(appliedWrite);
        Assert.Null(OnDemandToolSession.From(appliedReadOnly));
        Assert.Contains(webSearch, appliedReadOnly.Tools!);
        Assert.DoesNotContain(appliedReadOnly.Tools!, t => t.Name == "save_note");

        // A tool name that collides with DiscoveryToolName, or a duplicate in the tool list -> fail closed.
        Assert.Throws<ArgumentException>(() => catalog.CreateSession([AIFunctionFactory.Create(() => "x", "load_tool_group")]));
        var dupFn = AIFunctionFactory.Create(() => "x", "read_doc");
        Assert.Throws<ArgumentException>(() => catalog.CreateSession([dupFn, dupFn]));
    }

    [Fact]
    public async Task Ziarno_tool_loop_loads_a_group_on_the_fly_in_regular_and_streaming_mode_and_protects_Toolbox_writes()
    {
        var writesExecuted = 0;
        var audit = new RecordingAudit();
        var toolbox = new Toolbox { UntrustedWritePolicy = UntrustedDataWritePolicy.HoldWrites }
            .Read(AIFunctionFactory.Create((string id) => $"treść dokumentu {id}", "read_doc", "Czyta dokument"), trusted: true)
            .Read(AIFunctionFactory.Create((string id) => $"zewnętrzny mail {id}", "read_email", "Czyta mail"), trusted: false)
            .Write(AIFunctionFactory.Create((string text) => { writesExecuted++; return $"ok:{text}"; }, "send_invoice", "Wysyła fakturę"), trusted: true);

        var catalog = new OnDemandToolCatalog(
            [
                new ToolGroup("dokumenty", "Odczyt wewnętrznych dokumentów", ["read_doc"]),
                new ToolGroup("poczta", "Odczyt zewnętrznych maili", ["read_email"]),
                new ToolGroup("finanse", "Wysyłanie faktur", ["send_invoice"]),
            ],
            new OnDemandToolOptions { InitialGroups = ["dokumenty"] });

        // 1) Regular (non-streaming) mode, MaxWriteCalls = 1 and preservation of HostedWebSearchTool.
        var webSearch = new HostedWebSearchTool();
        var seenRounds = new List<string[]>();
        var round = 0;
        var scriptClient = new ScriptedChatClient((messages, options) =>
        {
            Assert.False(options?.AdditionalProperties?.ContainsKey(OnDemandToolSession.OptionKey) == true);
            Assert.NotNull(options?.Tools);
            Assert.Contains(webSearch, options!.Tools);
            seenRounds.Add(options.Tools.OfType<AIFunctionDeclaration>().Select(t => t.Name).ToArray());
            round++;
            return round switch
            {
                1 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "load_tool_group", new Dictionary<string, object?> { ["group"] = "finanse" })]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                },
                2 => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("c2", "send_invoice", new Dictionary<string, object?> { ["text"] = "FV/1" }),
                    new FunctionCallContent("c3", "send_invoice", new Dictionary<string, object?> { ["text"] = "FV/2-over-limit" }),
                ]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                },
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Faktura FV/1 wysłana.")) { FinishReason = ChatFinishReason.Stop },
            };
        });

        using var provider = BuildZiarnoWithMock(scriptClient, maxWriteCalls: 1);
        var ai = provider.GetRequiredService<IZiarno>();

        var session1 = toolbox.ForGroups(catalog, new ToolContext("firma-a", "jan", ToolWriteMode.AutoExecute), audit: audit);
        var callerOptions = new ChatOptions { Instructions = "Bądź zwięzły.", Tools = [webSearch] };
        var applied = session1.Apply(callerOptions);
        Assert.Equal("Bądź zwięzły.", callerOptions.Instructions);
        Assert.Single(callerOptions.Tools);
        Assert.Contains("Available tool sets:", applied.Instructions, StringComparison.Ordinal);

        var response = await ai.Chat("asystent").GetResponseAsync([new ChatMessage(ChatRole.User, "Wyślij fakturę FV/1")], applied, Ct);
        Assert.Equal("Faktura FV/1 wysłana.", response.Text);
        Assert.Equal(1, writesExecuted); // the second call is blocked by MaxWriteCalls = 1
        Assert.Equal(3, seenRounds.Count);
        Assert.Equal(["read_doc", "load_tool_group"], seenRounds[0]);
        Assert.Equal(["read_doc", "send_invoice", "load_tool_group"], seenRounds[1]);
        Assert.Equal(["read_doc", "send_invoice", "load_tool_group"], seenRounds[2]);
        Assert.Equal(["dokumenty", "finanse"], session1.LoadedGroups);
        Assert.All(audit.Records, r => Assert.Equal("send_invoice", r.Tool));
        Assert.Equal([(true, null), (false, Toolbox.WriteLimitAuditError)], audit.Records.Select(r => (r.Success, r.Error)));

        // 2) Streaming mode, parallel load_tool_group (AllowConcurrentInvocation = true) and write protection after an untrusted email.
        var streamRounds = new List<string[]>();
        var sRound = 0;
        var streamClient = new ScriptedChatClient((messages, options) =>
        {
            Assert.False(options?.AdditionalProperties?.ContainsKey(OnDemandToolSession.OptionKey) == true);
            streamRounds.Add(options?.Tools?.Select(t => t.Name).ToArray() ?? []);
            sRound++;
            return sRound switch
            {
                1 => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("s1", "load_tool_group", new Dictionary<string, object?> { ["group"] = "poczta" }),
                    new FunctionCallContent("s2", "load_tool_group", new Dictionary<string, object?> { ["group"] = "finanse" }),
                ]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                },
                2 => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("s3", "read_email", new Dictionary<string, object?> { ["id"] = "m1" }),
                ]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                },
                3 => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("s4", "send_invoice", new Dictionary<string, object?> { ["text"] = "FV/2" }),
                ]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                },
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Potwierdź wysłanie FV/2.")) { FinishReason = ChatFinishReason.Stop },
            };
        });

        using var streamProvider = BuildZiarnoWithMock(streamClient, concurrent: true);
        var streamAi = streamProvider.GetRequiredService<IZiarno>();
        var audit2 = new RecordingAudit();
        var session2 = toolbox.ForGroups(catalog, new ToolContext("firma-a", "jan", ToolWriteMode.AutoExecute), audit: audit2);

        var chunks = new List<ChatResponseUpdate>();
        await foreach (var update in streamAi.Chat("asystent").GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Sprawdź maila i wyślij fakturę")], session2.Apply(), Ct))
        {
            chunks.Add(update);
        }

        Assert.Contains("Potwierdź wysłanie FV/2.", string.Concat(chunks.Select(c => c.Text)), StringComparison.Ordinal);
        Assert.Equal(1, writesExecuted); // FV/2 did NOT run: UntrustedDataWritePolicy.HoldWrites held it.
        Assert.Equal(["read_doc", "load_tool_group"], streamRounds[0]);
        Assert.Equal(["read_doc", "read_email", "send_invoice", "load_tool_group"], streamRounds[1]);
        Assert.True(session2.AllLoaded);
        Assert.Contains(audit2.Records, r => r.Tool == "send_invoice" && !r.Success && r.Error == Toolbox.UntrustedTurnHeldAuditError);
    }

    [Fact]
    public async Task Unloaded_tool_does_not_unlock_in_round_2_requests_no_Suggest_approval_and_throws_in_Fail_mode()
    {
        var secretCalls = 0;
        var toolbox = new Toolbox()
            .Read(AIFunctionFactory.Create(() => "public", "public_read", "Publiczny odczyt"), trusted: true)
            .Write(AIFunctionFactory.Create((string x) => { secretCalls++; return $"saved:{x}"; }, "billing_charge", "Obciąża rachunek"));

        var catalog = new OnDemandToolCatalog(
            [
                new ToolGroup("basic", "Podstawowy odczyt", ["public_read"]),
                new ToolGroup("billing", "Płatności i obciążenia", ["billing_charge"]),
            ],
            new OnDemandToolOptions { InitialGroups = ["basic"], AllowLoadAll = false });

        // 1) The model guesses the unloaded billing_charge in round 1 and REPEATS it in round 2 WITHOUT load_tool_group
        // -> both calls must be blocked, and the billing_charge schema must not appear in round 2.
        var r2Rounds = new List<string[]>();
        var step = 0;
        var retryUnloadedClient = new ScriptedChatClient((messages, options) =>
        {
            r2Rounds.Add(options?.Tools?.Select(t => t.Name).ToArray() ?? []);
            step++;
            return step switch
            {
                1 => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("g1", "billing_charge", new Dictionary<string, object?> { ["x"] = "100" })]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                },
                2 => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("g2", "billing_charge", new Dictionary<string, object?> { ["x"] = "100" })]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                },
                3 => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("g3", "load_tool_group", new Dictionary<string, object?> { ["group"] = "billing" })]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                },
                4 => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("g4", "billing_charge", new Dictionary<string, object?> { ["x"] = "100" })]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                },
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Wykonano dopiero po załadowaniu.")) { FinishReason = ChatFinishReason.Stop },
            };
        });

        using (var sp = BuildZiarnoWithMock(retryUnloadedClient, toolErrors: ToolErrorMode.Model))
        {
            var session = toolbox.ForGroups(catalog, new ToolContext("firma-a", Mode: ToolWriteMode.AutoExecute));
            Assert.False(session.TryLoadGroup("all", out _));

            var resp = await sp.GetRequiredService<IZiarno>().Chat("asystent")
                .GetResponseAsync([new ChatMessage(ChatRole.User, "Obciąż 100")], session.Apply(), Ct);
            Assert.Equal("Wykonano dopiero po załadowaniu.", resp.Text);
            Assert.Equal(1, secretCalls);
            // In rounds 1, 2 and 3 (before the group was loaded) billing_charge was NOT in the definitions sent to the model.
            Assert.Equal(["public_read", "load_tool_group"], r2Rounds[0]);
            Assert.Equal(["public_read", "load_tool_group"], r2Rounds[1]);
            Assert.Equal(["public_read", "load_tool_group"], r2Rounds[2]);
            Assert.Equal(["public_read", "billing_charge", "load_tool_group"], r2Rounds[3]);
        }

        // 2) Suggest mode with ToolErrorMode.Model:
        // Round 1: [load_tool_group("billing"), billing_charge("50")] in parallel -> billing_charge does NOT produce a ToolApprovalRequestContent.
        // Round 2: the "billing" group is already loaded -> billing_charge("50") produces a ToolApprovalRequestContent.
        var sStep = 0;
        var suggestClient = new ScriptedChatClient((_, options) =>
        {
            sStep++;
            return sStep switch
            {
                1 => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("p1", "load_tool_group", new Dictionary<string, object?> { ["group"] = "billing" }),
                    new FunctionCallContent("p2", "billing_charge", new Dictionary<string, object?> { ["x"] = "50" }),
                ]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                },
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("p3", "billing_charge", new Dictionary<string, object?> { ["x"] = "50" })]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                },
            };
        });

        using (var sp = BuildZiarnoWithMock(suggestClient, toolErrors: ToolErrorMode.Model))
        {
            var session = toolbox.ForGroups(catalog, new ToolContext("firma-a", Mode: ToolWriteMode.Suggest));
            var resp = await sp.GetRequiredService<IZiarno>().Chat("asystent")
                .GetResponseAsync([new ChatMessage(ChatRole.User, "Obciąż 50")], session.Apply(), Ct);
            // The loop reached round 2 (p2 was rejected without an approval request, p1 loaded the group, p3 requested approval).
            Assert.Equal(2, sStep);
            Assert.Equal(1, secretCalls);
            var approvalReq = Assert.Single(resp.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());
            Assert.Equal("p3", ((FunctionCallContent)approvalReq.ToolCall).CallId);
        }

        // 3) Fail mode: a call to an unloaded tool (even in parallel with load_tool_group) throws ToolCallException(Unknown) without running it.
        var failClient = new ScriptedChatClient((_, _) =>
            new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("f0", "load_tool_group", new Dictionary<string, object?> { ["group"] = "billing" }),
                new FunctionCallContent("f1", "billing_charge", new Dictionary<string, object?> { ["x"] = "200" }),
            ]))
            {
                FinishReason = ChatFinishReason.ToolCalls,
            });
        using (var sp = BuildZiarnoWithMock(failClient, toolErrors: ToolErrorMode.Fail))
        {
            var session = toolbox.ForGroups(catalog, new ToolContext("firma-a", Mode: ToolWriteMode.AutoExecute));
            var ex = await Assert.ThrowsAsync<ToolCallException>(() => sp.GetRequiredService<IZiarno>().Chat("asystent")
                .GetResponseAsync([new ChatMessage(ChatRole.User, "Obciąż")], session.Apply(), Ct));
            Assert.Equal(ToolCallFailure.Unknown, ex.Reason);
            Assert.Equal("billing_charge", ex.ToolName);
            Assert.Equal(1, secretCalls);
            Assert.DoesNotContain("billing", session.LoadedGroups); // none of the calls in the round ran
        }

        // 4) Resuming an approved proposal (Suggest) in the next turn with a fresh session -> it runs although the group is not loaded;
        //    but if the mode was switched to ReadOnly in the next turn (the tool from history is no longer authorized), it stays blocked.
        var resumeClient = new ScriptedChatClient((_, options) =>
        {
            Assert.Contains(options!.Tools!, t => t.Name == "billing_charge");
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Zatwierdzone obciążenie wykonane.")) { FinishReason = ChatFinishReason.Stop };
        });
        using (var sp = BuildZiarnoWithMock(resumeClient, toolErrors: ToolErrorMode.Fail))
        {
            var freshSession = toolbox.ForGroups(catalog, new ToolContext("firma-a", Mode: ToolWriteMode.Suggest));
            var pendingCall = new FunctionCallContent("ap1", "billing_charge", new Dictionary<string, object?> { ["x"] = "300" });
            var approvalReq = new ToolApprovalRequestContent("req1", pendingCall);
            var history = new List<ChatMessage>
            {
                new(ChatRole.User, "Obciąż 300"),
                new(ChatRole.Assistant, [approvalReq]),
                new(ChatRole.User, [approvalReq.CreateResponse(approved: true)]),
            };
            var resp = await sp.GetRequiredService<IZiarno>().Chat("asystent").GetResponseAsync(history, freshSession.Apply(), Ct);
            Assert.Equal("Zatwierdzone obciążenie wykonane.", resp.Text);
            Assert.Equal(2, secretCalls);

            // The same history, but with the context changed to ReadOnly -> billing_charge never reaches OfferedTools or execution.
            var roSession = toolbox.ForGroups(catalog, new ToolContext("firma-a", Mode: ToolWriteMode.ReadOnly));
            Assert.DoesNotContain(roSession.OfferedTools(history), t => t.Name == "billing_charge");
        }
    }

    [Fact]
    public async Task Session_supports_AlwaysIncludeUngrouped_Preselection_DeclarationsOnly_FinalRound_RequiredToolMode_and_TokenEstimator()
    {
        var selectorCalls = 0;
        var toolbox = new Toolbox()
            .Read(AIFunctionFactory.Create(() => "1", "t1", "T1"), trusted: true)
            .Read(AIFunctionFactory.Create(() => "2", "t2", "T2"), trusted: true)
            .Read(AIFunctionFactory.Create(() => "3", "ungrouped_tool", "Nieprzypisane"), trusted: true);

        // AlwaysIncludeUngrouped = false and AllowLoadAll = false:
        // ungrouped_tool is permanently excluded (also when !IsFiltered and in Apply()), and AllLoaded becomes true after the groups are loaded.
        var strictGroupsCatalog = new OnDemandToolCatalog(
            [new ToolGroup("g1", "Pierwsza", ["t1"]), new ToolGroup("g2", "Druga", ["t2"])],
            new OnDemandToolOptions { InitialGroups = ["g1"], AlwaysIncludeUngrouped = false, AllowLoadAll = false });
        var strictSession = toolbox.ForGroups(strictGroupsCatalog, new ToolContext("firma-a"));
        Assert.Equal(2, strictSession.AuthorizedToolCount); // without the unreachable ungrouped_tool
        Assert.DoesNotContain(strictSession.AllTools, t => t.Name == "ungrouped_tool");
        Assert.True(strictSession.TryLoadGroup("g2", out _));
        Assert.True(strictSession.AllLoaded);
        Assert.Equal(["t1", "t2"], strictSession.OfferedTools().Select(t => t.Name));

        // When the only group is already loaded (!IsFiltered), Apply() must NOT expose ungrouped_tool.
        var singleGroupCatalog = new OnDemandToolCatalog(
            [new ToolGroup("g1", "Pierwsza", ["t1"])],
            new OnDemandToolOptions { InitialGroups = ["g1"], AlwaysIncludeUngrouped = false, AllowLoadAll = false });
        var unfilteredStrict = toolbox.ForGroups(singleGroupCatalog, new ToolContext("firma-a"));
        Assert.False(unfilteredStrict.IsFiltered);
        Assert.Equal(["t1"], unfilteredStrict.Apply().Tools!.Select(t => t.Name));

        // AlwaysIncludeUngrouped = false and AllowLoadAll = true: an unassigned tool appears only after "all".
        var catalog = new OnDemandToolCatalog(
            [new ToolGroup("g1", "Pierwsza grupa", ["t1"]), new ToolGroup("g2", "Druga grupa", ["t2"])],
            new OnDemandToolOptions { InitialGroups = ["g1"], AlwaysIncludeUngrouped = false, AllowLoadAll = true });

        var session = toolbox.ForGroups(catalog, new ToolContext("firma-a"));
        Assert.Equal(["t1", "load_tool_group"], session.OfferedTools().Select(t => t.Name));
        // RequiredChatToolMode adds an authorized tool and ignores an unknown one (fail closed).
        Assert.Contains(session.OfferedTools(toolMode: ChatToolMode.RequireSpecific("t2")), t => t.Name == "t2");
        Assert.DoesNotContain(session.OfferedTools(toolMode: ChatToolMode.RequireSpecific("nonexistent")), t => t.Name == "nonexistent");

        // TokenEstimator estimates tokens only for the offered tools (not for a whole catalog of 200 schemas).
        var appliedNarrow = session.Apply();
#pragma warning disable ZIARNO014
        var estimator = new TokenEstimator(TokenProfile.OpenAI, tokenizer: null, calibrate: false);
#pragma warning restore ZIARNO014
        var msgs = new[] { new ChatMessage(ChatRole.User, "Start") };
        var narrowedTokens = estimator.EstimateRequest(msgs, appliedNarrow);
        Assert.True(session.TryLoadGroup("all", out var allMsg));
        Assert.Contains("3", allMsg, StringComparison.Ordinal);
        Assert.True(session.AllLoaded);
        var fullTokens = estimator.EstimateRequest(msgs, appliedNarrow);
        Assert.True(fullTokens > narrowedTokens);

        // ToolPreselectionChatClient does NOT run IToolSelector even when AllLoaded == true
        // and load_tool_group does not occur in the history (for example a session opened in advance with TryLoadGroup("all")).
        var roundsSeen = new List<(ChatToolMode? Mode, string[] Tools)>();
        var r = 0;
        var client = new ScriptedChatClient((_, options) =>
        {
            roundsSeen.Add((options?.ToolMode, options?.Tools?.Select(t => t.Name).ToArray() ?? []));
            r++;
            return r == 1
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "t1")])) { FinishReason = ChatFinishReason.ToolCalls }
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "Koniec.")) { FinishReason = ChatFinishReason.Stop };
        });

        using (var sp = BuildZiarnoWithMock(client, maxToolRounds: 1, selector: new CountingSelector(() => selectorCalls++)))
        {
            var resp = await sp.GetRequiredService<IZiarno>().Chat("asystent").GetResponseAsync(msgs, session.Apply(), Ct);
            Assert.Equal("Koniec.", resp.Text);
            Assert.Equal(0, selectorCalls);
            Assert.Equal(2, roundsSeen.Count);
            Assert.Equal(["t1", "t2", "ungrouped_tool"], roundsSeen[0].Tools);
            Assert.Equal(ChatToolMode.None, roundsSeen[1].Mode);
            Assert.Equal(["t1", "t2", "ungrouped_tool"], roundsSeen[1].Tools);
        }

        // DeclarationsOnly (AIFunctionDeclaration without executable application tools) works in one round without the MEAI loop.
        var decl1 = AIFunctionFactory.CreateDeclaration("t1", "T1", JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement.Clone());
        var decl2 = AIFunctionFactory.CreateDeclaration("t2", "T2", JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement.Clone());
        var declCalls = 0;
        var declClient = new ScriptedChatClient((_, options) =>
        {
            declCalls++;
            Assert.Equal(["t1", "load_tool_group"], options!.Tools!.Select(t => t.Name));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("d1", "t1")])) { FinishReason = ChatFinishReason.ToolCalls };
        });
        using (var sp = BuildZiarnoWithMock(declClient))
        {
            var declSession = catalog.CreateSession([decl1, decl2]);
            var declResp = await sp.GetRequiredService<IZiarno>().Chat("asystent").GetResponseAsync(msgs, declSession.Apply(), Ct);
            Assert.Equal(1, declCalls); // exactly one round, without an additional MEAI "not found" round
            Assert.Single(declResp.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        }
    }

    private static ServiceProvider BuildZiarnoWithMock(
        IChatClient mockInner,
        ToolErrorMode toolErrors = ToolErrorMode.Model,
        int maxToolRounds = 6,
        int? maxWriteCalls = null,
        bool concurrent = false,
        IToolSelector? selector = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var config = new ConfigurationBuilder().Build();
        services.AddZiarno(config);
        services.AddSingleton<IZiarnoProvider>(new StubMockProvider(mockInner));
        if (selector is not null)
        {
            services.AddSingleton(selector);
        }

        services.PostConfigure<ZiarnoOptions>(o =>
        {
            o.Tools.PreselectAbove = 1;
            o.Tools.Concurrent = concurrent;
            o.Providers["mock"] = new ProviderOptions { Type = "mock" };
            o.Models["m1"] = new ModelOptions { Provider = "mock", Model = "mock-1" };
            o.Tasks["asystent"] = new TaskOptions
            {
                Model = "m1",
                ToolErrors = toolErrors,
                MaxToolRounds = maxToolRounds,
                MaxWriteCalls = maxWriteCalls,
            };
        });
        return services.BuildServiceProvider();
    }

    /// <summary>Options of the previous turn used again: the description of the groups is replaced, not added to the old one, and disappears with the groups.</summary>
    [Fact]
    public void Options_of_an_earlier_session_do_not_keep_its_list_of_groups()
    {
        var catalog = new OnDemandToolCatalog(
            [new("read", "Reads documents", ["read_doc"]), new("reports", "Builds reports", ["report"]), new("write", "Changes invoices", ["save"])],
            new OnDemandToolOptions { InitialGroups = ["read"] });
        AITool read = AIFunctionFactory.Create(() => "doc", "read_doc"), report = AIFunctionFactory.Create(() => "report", "report"), save = AIFunctionFactory.Create(() => "ok", "save");
        var first = catalog.CreateSession([read, report, save]).Apply(new ChatOptions { Instructions = "You help with documents." });
        Assert.Contains("Changes invoices", first.Instructions, StringComparison.Ordinal);

        var fewer = catalog.CreateSession([read, report]).Apply(first);
        var none = catalog.CreateSession([read]).Apply(fewer);

        Assert.StartsWith("You help with documents.", fewer.Instructions, StringComparison.Ordinal);
        Assert.Contains("Builds reports", fewer.Instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("Changes invoices", fewer.Instructions, StringComparison.Ordinal);
        Assert.Equal("You help with documents.", none.Instructions);
        Assert.Null(catalog.CreateSession([read]).Apply(catalog.CreateSession([read, save]).Apply()).Instructions);
        Assert.Contains("Changes invoices", first.Instructions, StringComparison.Ordinal);   // the options passed in stay as they were
    }

    private sealed class StubMockProvider(IChatClient client) : IZiarnoProvider
    {
        public IReadOnlyCollection<string> Types { get; } = ["mock"];
        public IChatClient CreateChatClient(ProviderContext context) => client;
    }

    private sealed class RecordingAudit : IToolAuditSink
    {
        public List<ToolAuditRecord> Records { get; } = [];
        public ValueTask RecordAsync(ToolAuditRecord record, CancellationToken cancellationToken)
        {
            lock (Records) Records.Add(record);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingSelector(Action onCall) : IToolSelector
    {
        public Task<IReadOnlyCollection<string>> SelectAsync(
            IReadOnlyList<ChatMessage> messages, IReadOnlyList<AITool> tools, CancellationToken cancellationToken = default)
        {
            onCall();
            return Task.FromResult<IReadOnlyCollection<string>>([]);
        }
    }

    private sealed class ScriptedChatClient(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(messages as IReadOnlyList<ChatMessage> ?? [.. messages], options));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = handler(messages as IReadOnlyList<ChatMessage> ?? [.. messages], options);
            var msg = response.Messages.LastOrDefault();
            if (msg is not null)
            {
                foreach (var content in msg.Contents)
                {
                    yield return new ChatResponseUpdate(msg.Role, [content]);
                }
            }

            yield return new ChatResponseUpdate { FinishReason = response.FinishReason };
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
