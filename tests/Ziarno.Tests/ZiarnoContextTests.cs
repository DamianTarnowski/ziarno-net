using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Budgets;

namespace Ziarno.Tests;

/// <summary>
/// The flow context for background work: the payer and the decision model choice pass to a worker only explicitly, and a budget with
/// <see cref="BudgetOptions.RequireSubject"/> stops a call without a payer before the request is sent (the real Anthropic client
/// and a local server, no model).
/// </summary>
public sealed class ZiarnoContextTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Budget_that_requires_a_payer_stops_the_call_before_the_provider()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var connections = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var socket = await server.AcceptSocketAsync(Ct);
                    Interlocked.Increment(ref connections);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
                {
                    return;
                }
            }
        }, Ct);

        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["lokalny"] = new() { Type = "Anthropic", Endpoint = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/", ApiKey = "nieistotny" };
            o.Models["haiku"] = new() { Provider = "lokalny", Model = "claude-haiku-5-5", Pricing = new() { InputPerMillion = 0.1m, OutputPerMillion = 0.5m } };
            o.Tasks["default"] = new() { Model = "haiku" };
            o.Retry.MaxRetries = 0;
        }).AddAnthropic();
        services.AddSingleton<ILlmBudget>(new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m)));
        services.AddSingleton(new BudgetOptions { RequireSubject = true });
        await using var host = services.BuildServiceProvider();
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var forgotten = await Assert.ThrowsAsync<InvalidOperationException>(() => chat.GetResponseAsync("Ile mam faktur?", cancellationToken: Ct));

        Assert.Contains("ZiarnoContext", forgotten.Message, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref connections)); // the request was not sent

        // With the context from the job the call goes to the provider (here the server drops the connection: a provider error, not a missing payer).
        using (new ZiarnoContext("firma-a").Use())
        {
            await Assert.ThrowsAsync<LlmException>(() => chat.GetResponseAsync("Ile mam faktur?", cancellationToken: Ct));
        }

        Assert.True(Volatile.Read(ref connections) > 0);
        server.Stop();
    }
}
