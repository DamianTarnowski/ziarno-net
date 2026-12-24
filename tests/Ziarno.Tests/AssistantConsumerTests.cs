using Microsoft.Extensions.AI;
using System.Text.Json;
using Ziarno.Assistant;
using Ziarno.Tools;
using static Ziarno.Tests.AssistantContextTests;

namespace Ziarno.Tests;

/// <summary>
/// Two mappings of data shapes used by real applications, on synthetic data. A real Toolbox/AIFunction,
/// without a model or a backend; this checks the SDK bridge, not an application.
/// </summary>
public sealed class AssistantConsumerTests
{
    // The default AIFunctionFactory in MEAI serializes a method result to JsonElement; the type and the exact text are checked.
    private static string TextResult(object? result)
    {
        var json = Assert.IsType<JsonElement>(result);
        Assert.Equal(JsonValueKind.String, json.ValueKind);
        return json.GetString()!;
    }

    [Fact]
    public async Task Role_catalog_and_server_facts_reach_the_tool_outside_the_model_schema()
    {
        var claim = new AssistantContextClaim("/pro/lejek", "navigation-1", Json("""
            {"screenTitle":"Portfel","trail":["/pro/selekcja"],"appVersion":"synthetic","online":true}
            """));
        var snapshot = new AssistantContextSnapshot(claim, "screen-catalog-1", Json("""
            {"role":"Advisor","screenName":"Portfel","availableScreens":["/pro/lejek","/pro/selekcja"],
             "facts":{"activeClients":2},"actingForClient":false}
            """), [new("guide:synthetic", "v1"), new("counts:synthetic", "v7")]);
        var toolbox = new Toolbox().Read(AIFunctionFactory.Create(
            (ToolContext context) => AssistantContextSnapshot.From(context).Data.GetProperty("facts").GetProperty("activeClients").GetInt32().ToString(),
            Toolbox.FactoryOptions("screen_facts", "Fakty ekranu roli.")), trusted: true);
        var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(toolbox.For(snapshot.Bind(new ToolContext("synthetic-app-a", "advisor-a")))));
        Assert.Empty(tool.JsonSchema.GetProperty("properties").EnumerateObject());
        Assert.Equal("2", TextResult(await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken)));
        Assert.Equal("/pro/lejek", snapshot.Claim.Screen);
        Assert.Equal("Advisor", snapshot.Data.GetProperty("role").GetString());
    }

    [Fact]
    public async Task Unsaved_step_and_offline_state_have_client_origin_and_navigation_or_account_change_does_not_replace_a_running_turn()
    {
        var onPhone = new AssistantContextClaim("protocol-2027", "ui-step-7", Json("""
            {"projectId":"synthetic-a","machineId":"synthetic-machine-a","step":7,
             "document":{"insulationL1PE":0.4},"phone":{"pendingChanges":3,"conflicts":1,"filter":"todo"}}
            """));
        var first = new AssistantContextSnapshot(onPhone, "draft-v8", Json("""
            {"project":"synthetic-a","machine":"synthetic-machine-a","stepMissing":["insulationL2PE"],"serverStage":"A"}
            """), [new("draft:synthetic-machine-a", "v8")]);
        var current = first.Bind(new ToolContext("synthetic-app-b", "electrician-a"));
        var box = new Toolbox().Read(AIFunctionFactory.Create((ToolContext context) =>
            {
                var captured = AssistantContextSnapshot.From(context);
                return context.User + ":" + captured.Revision + ":" + captured.Claim.Data.GetProperty("step").GetInt32();
            }, Toolbox.FactoryOptions("current_step", "Krok z migawki tury.")), trusted: true);
        var inFlight = Assert.IsAssignableFrom<AIFunction>(Assert.Single(box.For(current)));

        // The application starts the next turn with a new snapshot and identity; its variables are not the context of the running tool.
        var next = new AssistantContextSnapshot(new("protocol-2027", "ui-step-2", Json("""{"step":2}""")), "draft-v9",
            Json("""{"project":"synthetic-b"}"""), [new("draft:synthetic-machine-b", "v9")]);
        current = next.Bind(new ToolContext("synthetic-app-b", "electrician-b"));
        var nextTurn = Assert.IsAssignableFrom<AIFunction>(Assert.Single(box.For(current)));
        Assert.Equal("electrician-a:draft-v8:7", TextResult(await inFlight.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken)));
        Assert.Equal("electrician-b:draft-v9:2", TextResult(await nextTurn.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken)));
        Assert.Equal(0.4m, first.Claim.Data.GetProperty("document").GetProperty("insulationL1PE").GetDecimal());
        Assert.Equal(3, first.Claim.Data.GetProperty("phone").GetProperty("pendingChanges").GetInt32());
        Assert.Equal("v8", Assert.Single(first.Sources).Version);
    }

    [Fact]
    public async Task Feedback_tool_takes_the_ID_original_and_snapshot_from_the_server_and_the_model_gives_only_the_kind_and_summary()
    {
        const string original = "Zgłoś: w kroku 5 Zapisz nie reaguje przy pierwszym dotknięciu.";
        const string id = "durable-backend-command-1";
        AssistantFeedback? received = null;
        var snapshot = Snapshot();
        var box = new Toolbox().Write(AIFunctionFactory.Create((string kind, string modelSummary, ToolContext context) =>
            {
                received = new AssistantFeedback(id, kind, original, modelSummary, AssistantContextSnapshot.From(context));
                return received.Id;
            }, Toolbox.FactoryOptions("submit_feedback", "Przekazuje zgłoszenie do backendu aplikacji.")), trusted: true);
        var caller = snapshot.Bind(new ToolContext("synthetic", "actor-a", ToolWriteMode.AutoExecute));
        var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(box.For(caller)));
        Assert.Equal(["kind", "modelSummary"], tool.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(id, TextResult(await tool.InvokeAsync(new AIFunctionArguments { ["kind"] = "bug", ["modelSummary"] = "Przycisk nie reaguje." }, TestContext.Current.CancellationToken)));
        Assert.NotNull(received);
        Assert.Equal(original, received.OriginalMessage);
        Assert.Equal("Przycisk nie reaguje.", received.ModelSummary);
        Assert.Same(snapshot, received.Context);
        Assert.IsType<ApprovalRequiredAIFunction>(Assert.Single(box.For(caller with { Mode = ToolWriteMode.Suggest })));
        Assert.Empty(box.For(caller with { Mode = ToolWriteMode.ReadOnly }));
    }
}
