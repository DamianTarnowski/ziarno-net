using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Ziarno.Providers;

internal sealed partial class LiteLlmCatalogStartup(IServiceProvider services, IHttpClientFactory clients,
    IOptions<ZiarnoOptions> settings, ILogger<LiteLlmCatalogStartup> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var options = settings.Value;
        if (!options.Tasks.Values.Any(task => task.LiteLlmApproval is not null)) return;

        var ai = services.GetRequiredService<IZiarno>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var candidates = options.Tasks.Where(pair => pair.Value.LiteLlmApproval is not null)
            .SelectMany(pair => ai.Route(pair.Key).Candidates.Select(model => (Task: pair.Key, Model: model)));
        await Task.WhenAll(candidates.Select(async candidate =>
        {
            var model = candidate.Model;
            using var client = clients.CreateClient(ProviderContext.HttpClientNameFor(model.Provider));
            try
            {
                if (model.LiteLlmPin is { } pin)
                    await pin.CheckAtStartupAsync(client, options.Providers[model.Provider].ApiKey, limit.Token).ConfigureAwait(false);
            }
            catch (LlmException e)
            {
                LogUnavailable(logger, candidate.Task, model.ModelAlias, e.Message);
            }
            catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                LogUnavailable(logger, candidate.Task, model.ModelAlias, "The catalog could not be read before the timeout.");
            }
        })).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, EventName = "model.alias.changed", Message = "Task {Task}, model {Model}. {Reason}")]
    private static partial void LogUnavailable(ILogger logger, string task, string model, string reason);
}
