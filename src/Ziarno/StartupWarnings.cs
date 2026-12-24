using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ziarno;

/// <summary>
/// Ziarno logs what it thinks of the configuration (an unknown name of a setting, a retired model) when it is created. In a web application that would
/// be the first request, and whoever checks the log after a deployment would see nothing.
/// </summary>
internal sealed partial class StartupWarnings(IServiceProvider services, ILogger<StartupWarnings> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _ = services.GetService<IZiarno>();
        }
        catch (Exception ex)
        {
            // The first use reports it to the caller; an application that starts without a working model keeps starting.
            LogNotCreated(logger, ex.GetType().Name);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ziarno could not be created at startup ({Exception}); the first call will report the reason")]
    private static partial void LogNotCreated(ILogger logger, string exception);
}
