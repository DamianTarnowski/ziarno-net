using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Ziarno.Tools;

namespace Ziarno.Tests;

public enum TicketStatus
{
    New,

    [JsonStringEnumMemberName("in-progress")]
    InProgress,
}

public static partial class TicketStatusTools
{
    [ZiarnoTool, Description("Lists tickets.")]
    public static string List(TicketStatus status) => status.ToString();
}

public sealed class GeneratedJsonNamesTests
{
    [Theory]
    [InlineData("InProgress")]
    [InlineData("in-progress")]
    [InlineData("In-Progress")]
    public async Task Enum_parameter_accepts_the_name_the_model_saw_in_a_result(string name) =>
        Assert.Contains("InProgress", (await TicketStatusTools.ListTool().InvokeAsync(new() { ["status"] = JsonSerializer.SerializeToElement(name) }, TestContext.Current.CancellationToken))?.ToString(), StringComparison.Ordinal);
}
