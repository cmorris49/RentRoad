using Microsoft.Extensions.Options;

namespace RentRoad.Services.Email;

/// <summary>
/// Processes only new durable rental intents outside request transactions and pauses safely while disabled.
/// </summary>
public sealed class RentalEmailWorker(
    IServiceScopeFactory scopes,
    IOptions<OutboundEmailOptions> options,
    ILogger<RentalEmailWorker> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (options.Value.Enabled && options.Value.RentalNotificationsEnabled)
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var dispatcher = scope.ServiceProvider.GetRequiredService<RentalEmailDispatcher>();
                    for (var index = 0; index < 10 && await dispatcher.ProcessOneAsync(stoppingToken); index++)
                    {
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogWarning(
                        "Rental email processing paused ({FailureType}); committed rentals are unaffected.",
                        exception.GetType().Name);
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
