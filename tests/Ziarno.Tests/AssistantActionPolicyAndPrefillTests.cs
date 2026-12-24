#pragma warning disable ZIARNO012, ZIARNO017

using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Assistant;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Safe navigation actions and form prefill actions (<see cref="AssistantAppActionPolicy"/>,
/// <see cref="AssistantAppActionTurnSink"/>) and the two-phase, owner-isolated prefill store
/// (<see cref="AssistantFormPrefillStore"/>).
/// </summary>
public sealed class AssistantActionPolicyAndPrefillTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Action_policy_enforces_roles_prefill_fields_routes_labels_trial_validation_and_the_turn_limit()
    {
        // Fail-fast validation of the policy configuration.
        Assert.Throws<ArgumentException>(() => new AssistantAppActionPolicy([]));
        Assert.Throws<ArgumentException>(() => new AssistantAppActionPolicy([
            new AssistantAppActionRule { Place = "sprawa", Label = "Otwórz sprawę" }, // no AllowedRoles and AllowAnyRole = false
        ]));
        Assert.Throws<ArgumentException>(() => new AssistantAppActionPolicy([
            new AssistantAppActionRule { Place = "sprawa", Label = "Otwórz sprawę", AllowedRoles = ["Admin"], AllowAnyRole = true }, // mutually exclusive
        ]));
        Assert.Throws<ArgumentException>(() => new AssistantAppActionPolicy([
            new AssistantAppActionRule { Place = "sprawa", Section = "negocjacje", Label = "A", AllowAnyRole = true },
            new AssistantAppActionRule { Place = "SPRAWA", Section = "NEGOCJACJE", Label = "B", AllowAnyRole = true },
        ]));
        Assert.Throws<ArgumentException>(() => new AssistantAppActionPolicy([
            new AssistantAppActionRule
            {
                Place = "sprawa",
                Label = "Sprawa",
                AllowAnyRole = true,
                ResourceIdMode = AssistantResourceIdMode.Optional,
                RouteTemplate = "/sprawy/{resourceId}", // {resourceId} requires Required
            },
        ]));
        Assert.Throws<ArgumentException>(() => new AssistantAppActionPolicy([
            new AssistantAppActionRule
            {
                Place = "sprawa",
                Label = "Sprawa",
                AllowAnyRole = true,
                RouteTemplate = "/javascript:alert(1)",
            },
        ]));
        Assert.Throws<ArgumentException>(() => new AssistantAppActionPolicy([
            new AssistantAppActionRule
            {
                Place = "sprawa",
                Label = "Sprawa",
                AllowAnyRole = true,
                ResourceIdMode = AssistantResourceIdMode.Required,
                RouteTemplate = "/sprawy/{unknown}",
            },
        ]));

        // Validation of safe relative routes (including a colon, %3A, %252e, invalid UTF-8 %C0%AF/%FF/%ED%A0%80, /a//).
        Assert.True(AssistantAppActionPolicy.TryNormalizeSafeRelativeRoute("/", out var rootRoute));
        Assert.Equal("/", rootRoute);
        Assert.True(AssistantAppActionPolicy.TryNormalizeSafeRelativeRoute("/sprawy/42/negocjacje/", out var normRoute));
        Assert.Equal("/sprawy/42/negocjacje", normRoute);
        Assert.True(AssistantAppActionPolicy.TryNormalizeSafeRelativeRoute("/sprawy/sprawa%20%C4%85", out var encodedOk));
        Assert.Equal("/sprawy/sprawa%20%C4%85", encodedOk);
        foreach (var badRoute in new[]
        {
            null, "", "sprawy/42", "//evil.com/x", "https://evil.com/x", "/a//b", "/a//", "/a///", "/a/../b", "/a/./b",
            "/javascript:alert(1)", "/data:text/html,x", "/http:evil.com", "/javascript%3Aalert(1)", "/javascript%3aalert(1)",
            "/a/%2e%2e/b", "/a/%252e%252e/b", "/a/%252f/b", "/a/%2fb", "/a/%5cb", "/a/%00b", "/a/%ZZ",
            "/a/%C0%AF/b", "/a/%C0%AE%C0%AE/b", "/a/%FF/b", "/a/%ED%A0%80/b",
            "/a\\b", "/a?x=1", "/a#frag", "/sprawy/\u202E42", "/sprawy/42\n",
        })
        {
            Assert.False(AssistantAppActionPolicy.TryNormalizeSafeRelativeRoute(badRoute, out _), $"The route should be rejected: {badRoute}");
        }

        // A policy with roles, a ResourceId validator, a RouteTemplate, a closed list of fields and trial validation.
        var trialPolicy = new AssistantAppActionPolicy(
            [
                new AssistantAppActionRule
                {
                    Place = "sprawa",
                    Section = "negocjacje",
                    Label = "Otwórz negocjacje",
                    LabelFormatter = req => $"Negocjacje sprawy {req.ResourceId}",
                    AllowedRoles = ["Owner", "Advisor"],
                    ResourceIdMode = AssistantResourceIdMode.Required,
                    ResourceIdValidator = id => id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-'),
                    RouteTemplate = "/sprawy/{resourceId}/negocjacje",
                    AllowedPrefillFields = ["counterpart", "summary"],
                    AllowMultilinePrefill = true,
                    MaxPrefillValueChars = 200,
                },
                new AssistantAppActionRule
                {
                    Place = "raporty",
                    Label = "Przejdź do raportów",
                    AllowedRoles = ["Owner"],
                    RouteBuilder = req => req.ResourceId == "evil" ? "/javascript:alert(1)" : "/raporty",
                    ResourceIdMode = AssistantResourceIdMode.Optional,
                },
                new AssistantAppActionRule
                {
                    Place = "pomoc",
                    Label = "Otwórz pomoc",
                    AllowAnyRole = true,
                    RouteTemplate = "/pomoc",
                },
            ],
            new AssistantAppActionPolicyOptions
            {
                MaxActionsPerTurn = 2,
                TrialValidatorAsync = (owner, action, _) =>
                {
                    if (action.ResourceId == "blocked-99")
                    {
                        return ValueTask.FromResult(AssistantAppActionTrialResult.Deny("Brak dostępu do tej sprawy."));
                    }

                    if (action.ResourceId == "boom-99")
                    {
                        throw new InvalidOperationException("Sekret bazy: Haslo123!");
                    }

                    return ValueTask.FromResult(AssistantAppActionTrialResult.Allow("Data z przepisu — do sprawdzenia.\u202E"));
                },
            });

        var advisor = new AssistantScreenOwner("kancelaria-1", "jan", "Advisor", "rev-1");
        var client = new AssistantScreenOwner("kancelaria-1", "klient-1", "Client", "rev-1");
        var emptyOwner = new AssistantScreenOwner();

        // An empty owner is rejected fail-closed (also for an AllowAnyRole rule and for CreateTurnSink).
        Assert.Throws<ArgumentException>(() => trialPolicy.CreateTurnSink(emptyOwner));
        var emptyOwnerResult = await trialPolicy.EvaluateAsync(emptyOwner, [new AssistantAppActionRequest("pomoc")], Ct);
        Assert.Empty(emptyOwnerResult.Allowed);
        Assert.Equal(AssistantAppActionRejectionReason.InvalidOwner, Assert.Single(emptyOwnerResult.Rejected).Reason);

        // The synchronous Evaluate must throw when TrialValidatorAsync is configured (fail-closed).
        Assert.Throws<InvalidOperationException>(() => trialPolicy.Evaluate(advisor, [new AssistantAppActionRequest("pomoc")]));

        // A batch with valid and rejected actions, a duplicate and an exceeded turn limit.
        var batch = await trialPolicy.EvaluateAsync(
            advisor,
            [
                new AssistantAppActionRequest(
                    "sprawa",
                    "negocjacje",
                    "sprawa-42",
                    new Dictionary<string, string> { ["counterpart"] = "Bank Alfa", ["summary"] = "Linia 1\r\nLinia 2" }),
                // Duplicate of an identical action
                new AssistantAppActionRequest(
                    "sprawa",
                    "negocjacje",
                    "sprawa-42",
                    new Dictionary<string, string> { ["counterpart"] = "Bank Alfa", ["summary"] = "Linia 1\nLinia 2" }),
                // Disallowed field (an attempt to inject a decision)
                new AssistantAppActionRequest(
                    "sprawa",
                    "negocjacje",
                    "sprawa-42",
                    new Dictionary<string, string> { ["decision"] = "approved" }),
                // Disallowed BiDi character in a prefill value
                new AssistantAppActionRequest(
                    "sprawa",
                    "negocjacje",
                    "sprawa-42",
                    new Dictionary<string, string> { ["counterpart"] = "Bank \u202EAlfa" }),
                // Path traversal in ResourceId
                new AssistantAppActionRequest("sprawa", "negocjacje", "../admin"),
                // Role without access to reports
                new AssistantAppActionRequest("raporty"),
                // Trial validation refuses
                new AssistantAppActionRequest("sprawa", "negocjacje", "blocked-99"),
                // Trial validation exception -> fail-closed without leaking the exception text
                new AssistantAppActionRequest("sprawa", "negocjacje", "boom-99"),
                // Second valid action (reaches the limit of 2)
                new AssistantAppActionRequest("pomoc"),
                // Third valid action, but above MaxActionsPerTurn = 2
                new AssistantAppActionRequest("sprawa", "negocjacje", "sprawa-43"),
            ],
            Ct);

        Assert.Equal(2, batch.Allowed.Count);
        var first = batch.Allowed[0];
        Assert.Equal("sprawa", first.Place);
        Assert.Equal("negocjacje", first.Section);
        Assert.Equal("sprawa-42", first.ResourceId);
        Assert.Equal("Negocjacje sprawy sprawa-42", first.Label);
        Assert.Equal("/sprawy/sprawa-42/negocjacje", first.Route);
        Assert.Equal("Linia 1\nLinia 2", first.PrefillFields["summary"]);
        Assert.Equal(["Data z przepisu — do sprawdzenia."], first.Warnings); // BiDi removed from the warning
        Assert.IsNotType<List<string>>(first.Warnings); // immutable collection

        // Native AOT JSON serialization without reflection.
        using var jsonDoc = JsonDocument.Parse(first.ToJson());
        Assert.Equal("ziarno.assistant-app-action.v1", jsonDoc.RootElement.GetProperty("schema").GetString());
        Assert.Equal("/sprawy/sprawa-42/negocjacje", jsonDoc.RootElement.GetProperty("route").GetString());
        Assert.False(jsonDoc.RootElement.TryGetProperty("autoSubmit", out _));

        // All 8 rejections have the right reason and the secret from the validator exception does not leak.
        Assert.Equal(8, batch.Rejected.Count);
        Assert.Equal(AssistantAppActionRejectionReason.DuplicateAction, batch.Rejected[0].Reason);
        Assert.Equal(AssistantAppActionRejectionReason.DisallowedPrefillField, batch.Rejected[1].Reason);
        Assert.Equal(AssistantAppActionRejectionReason.InvalidPrefillValue, batch.Rejected[2].Reason);
        Assert.Equal(AssistantAppActionRejectionReason.InvalidResourceId, batch.Rejected[3].Reason);
        Assert.Equal(AssistantAppActionRejectionReason.RoleDenied, batch.Rejected[4].Reason);
        Assert.Equal(AssistantAppActionRejectionReason.TrialValidationDenied, batch.Rejected[5].Reason);
        Assert.Equal(AssistantAppActionRejectionReason.TrialValidationDenied, batch.Rejected[6].Reason);
        Assert.DoesNotContain("Haslo123", batch.Rejected[6].Detail ?? "", StringComparison.Ordinal);
        Assert.Equal(AssistantAppActionRejectionReason.LimitExceeded, batch.Rejected[7].Reason);

        // RouteBuilder returning "/javascript:alert(1)" -> fail-closed InvalidGeneratedRoute.
        var owner = new AssistantScreenOwner("kancelaria-1", "szef", "Owner", "rev-1");
        var badRouteResult = await trialPolicy.EvaluateAsync(owner, [new AssistantAppActionRequest("raporty", ResourceId: "evil")], Ct);
        Assert.Empty(badRouteResult.Allowed);
        Assert.Equal(AssistantAppActionRejectionReason.InvalidGeneratedRoute, Assert.Single(badRouteResult.Rejected).Reason);

        // The Client role sees only "pomoc" in the tool schema (the view names "sprawa"/"raporty" do not leak).
        var clientSink = trialPolicy.CreateTurnSink(client);
        Assert.True(clientSink.TryCreateTool(out var clientTool));
        var placeEnum = clientTool.JsonSchema.GetProperty("properties").GetProperty("place").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["pomoc"], placeEnum);
        Assert.False(clientTool.JsonSchema.GetProperty("properties").TryGetProperty("resourceId", out _));
        Assert.False(clientTool.JsonSchema.GetProperty("properties").TryGetProperty("prefillFields", out _));

        // The tool schema for the Advisor role passes the strict ToolCatalogPreflight for OpenAI and Anthropic (0 errors, 0 optional fields).
        var advisorSink = trialPolicy.CreateTurnSink(advisor);
        var advisorTool = advisorSink.CreateTool();
        var advisorBox = new Toolbox().Read(advisorTool, trusted: true);
        var openaiReport = advisorBox.Preflight(new ToolCatalogPreflightOptions { Profile = StrictProviderProfile.OpenAI });
        var anthropicReport = advisorBox.Preflight(new ToolCatalogPreflightOptions { Profile = StrictProviderProfile.Anthropic });
        Assert.True(openaiReport.IsClean, string.Join("; ", openaiReport.Issues.Select(i => i.Message)));
        Assert.True(anthropicReport.IsClean, string.Join("; ", anthropicReport.Issues.Select(i => i.Message)));
        var anthropicEntry = Assert.Single(anthropicReport.Tools);
        Assert.Equal(ToolStrictDisposition.Strict, anthropicEntry.Disposition);
        Assert.Equal(0, anthropicEntry.OptionalParameters);

        // Validation of the tool name and description.
        Assert.Throws<ArgumentException>(() => advisorSink.TryCreateTool(out _, name: "zla nazwa!"));
        Assert.Throws<ArgumentException>(() => advisorSink.TryCreateTool(out _, description: "Opis\u202E"));

        // A role without any allowed rule -> TryCreateTool = false, CreateTool throws.
        var strictPolicy = new AssistantAppActionPolicy([
            new AssistantAppActionRule { Place = "admin", Label = "Admin", AllowedRoles = ["Admin"] },
        ]);
        var noAccessSink = strictPolicy.CreateTurnSink(client);
        Assert.False(noAccessSink.TryCreateTool(out _));
        Assert.Throws<InvalidOperationException>(() => noAccessSink.CreateTool());
    }

    [Fact]
    public async Task Turn_buffer_and_AOT_tool_are_thread_safe_and_audit_invalid_arguments()
    {
        var trialCalls = 0;
        var policy = new AssistantAppActionPolicy(
            [
                new AssistantAppActionRule
                {
                    Place = "sprawa",
                    Section = "karta",
                    Label = "Karta sprawy",
                    AllowedRoles = ["Advisor"],
                    ResourceIdMode = AssistantResourceIdMode.Required,
                    RouteTemplate = "/sprawy/{resourceId}/karta",
                    AllowedPrefillFields = ["note"],
                },
            ],
            new AssistantAppActionPolicyOptions
            {
                MaxActionsPerTurn = 2,
                TrialValidatorAsync = async (_, _, ct) =>
                {
                    Interlocked.Increment(ref trialCalls);
                    await Task.Delay(10, ct);
                    return AssistantAppActionTrialResult.Allow();
                },
            });

        var owner = new AssistantScreenOwner("t1", "u1", "Advisor", "s1");
        var sink = policy.CreateTurnSink(owner);

        // A token cancelled in advance throws OperationCanceledException without mutating the buffer.
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await sink.TryAddAsync(new AssistantAppActionRequest("sprawa", "karta", "id-cancel"), cancelledCts.Token));
        Assert.Empty(sink.Actions);
        Assert.Empty(sink.Rejections);

        // Parallel calls: serialization through the gate means duplicates and excess actions do NOT cause an unnecessary TrialValidatorAsync call.
        var tasks = new[]
        {
            sink.TryAddAsync(new AssistantAppActionRequest("sprawa", "karta", "id-1"), Ct).AsTask(),
            sink.TryAddAsync(new AssistantAppActionRequest("sprawa", "karta", "id-1"), Ct).AsTask(),
            sink.TryAddAsync(new AssistantAppActionRequest("sprawa", "karta", "id-2"), Ct).AsTask(),
            sink.TryAddAsync(new AssistantAppActionRequest("sprawa", "karta", "id-3"), Ct).AsTask(),
            sink.TryAddAsync(new AssistantAppActionRequest("sprawa", "karta", "id-4"), Ct).AsTask(),
        };
        await Task.WhenAll(tasks);

        Assert.Equal(2, sink.Actions.Count);
        Assert.Equal(2, trialCalls); // exactly 2 validator calls instead of 5
        Assert.Equal(3, sink.Rejections.Count);

        // The tool plugged into Toolbox.Read (strict checks of types, unknown arguments and duplicates, with a full trace in Rejections).
        var toolSink = policy.CreateTurnSink(owner);
        var tool = toolSink.CreateTool();
        var box = new Toolbox().Read(tool, trusted: true);
        var bound = Assert.Single(box.For(new ToolContext("t1", "u1", ToolWriteMode.ReadOnly)).OfType<AIFunction>());

        using var prefillArg = JsonDocument.Parse("""[{"key":"note","value":"Sprawdzić wpis"}]""");
        var okReply = await bound.InvokeAsync(
            new AIFunctionArguments
            {
                ["place"] = "sprawa",
                ["section"] = "karta",
                ["resourceId"] = "id-77",
                ["prefillFields"] = prefillArg.RootElement.Clone(),
            },
            Ct);
        Assert.Contains("Karta sprawy", okReply?.ToString() ?? "", StringComparison.Ordinal);
        Assert.Single(toolSink.Actions);

        // An unknown argument (e.g. an attempt to pass autoSubmit: true) -> rejected and recorded in Rejections.
        var unknownArgReply = await bound.InvokeAsync(
            new AIFunctionArguments { ["place"] = "sprawa", ["autoSubmit"] = true },
            Ct);
        Assert.Contains("InvalidRequest", unknownArgReply?.ToString() ?? "", StringComparison.Ordinal);

        // A number instead of text in resourceId -> rejected (not silently turned into null).
        using var intElem = JsonDocument.Parse("42");
        var nonStringReply = await bound.InvokeAsync(
            new AIFunctionArguments { ["place"] = "sprawa", ["section"] = "karta", ["resourceId"] = intElem.RootElement.Clone() },
            Ct);
        Assert.Contains("InvalidRequest", nonStringReply?.ToString() ?? "", StringComparison.Ordinal);

        // A duplicate property in an array item and a duplicate key in an object -> rejected and recorded in Rejections.
        using var dupItemProp = JsonDocument.Parse("""[{"key":"note","key":"note","value":"x"}]""");
        var dupPropReply = await bound.InvokeAsync(
            new AIFunctionArguments { ["place"] = "sprawa", ["section"] = "karta", ["resourceId"] = "id-78", ["prefillFields"] = dupItemProp.RootElement.Clone() },
            Ct);
        Assert.Contains("InvalidPrefillValue", dupPropReply?.ToString() ?? "", StringComparison.Ordinal);

        using var dupObjKey = JsonDocument.Parse("""{"note":"safe","note":"evil"}""");
        var dupObjReply = await bound.InvokeAsync(
            new AIFunctionArguments { ["place"] = "sprawa", ["section"] = "karta", ["resourceId"] = "id-79", ["prefillFields"] = dupObjKey.RootElement.Clone() },
            Ct);
        Assert.Contains("InvalidPrefillValue", dupObjReply?.ToString() ?? "", StringComparison.Ordinal);

        // A disallowed field through the tool -> rejection without adding to Actions.
        using var badPrefillArg = JsonDocument.Parse("""[{"key":"status","value":"zatwierdzony"}]""");
        var badReply = await bound.InvokeAsync(
            new AIFunctionArguments
            {
                ["place"] = "sprawa",
                ["section"] = "karta",
                ["resourceId"] = "id-80",
                ["prefillFields"] = badPrefillArg.RootElement.Clone(),
            },
            Ct);
        Assert.Contains("DisallowedPrefillField", badReply?.ToString() ?? "", StringComparison.Ordinal);

        Assert.Single(toolSink.Actions);
        Assert.Equal(5, toolSink.Rejections.Count); // all 5 rejections are visible in the audit
    }

    /// <summary>A rule gives a route with letters outside ASCII as they are, and the address of the page has them encoded.</summary>
    [Fact]
    public void Route_with_national_letters_matches_the_encoded_address_of_the_page()
    {
        var owner = new AssistantScreenOwner("tenant-a", "jan", "Advisor", "rev-1");
        var store = new AssistantFormPrefillStore();
        var action = Assert.Single(new AssistantAppActionPolicy([
            new AssistantAppActionRule
            {
                Place = "reports", Section = "new", Label = "New report", AllowAnyRole = true, RouteTemplate = "/zgłoszenia/nowe", AllowedPrefillFields = ["summary"],
            },
        ]).Evaluate(owner, [new AssistantAppActionRequest("reports", "new", null, new Dictionary<string, string> { ["summary"] = "Failure" })]).Allowed);
        store.Stage(owner, action);
        var address = new Uri("http://localhost/zgłoszenia/nowe").AbsolutePath;

        Assert.StartsWith("/zg%C5%82", address, StringComparison.Ordinal);
        Assert.True(store.HasPendingFor(owner, address));
        Assert.True(store.MarkArrived(owner, address));
        Assert.True(store.TryConsume(owner, address, isFormDirty: false).IsConsumed);
    }
}
