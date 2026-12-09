using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Shoreline.Api.Features;

/// <summary>
/// Periodically removes expired, uncommitted file-replace staging uploads so
/// abandoned sessions never leak stored objects.
/// </summary>
public sealed class FileReplaceStagingCleanupWorker(
    IServiceScopeFactory scopes,
    IHostEnvironment environment,
    ILogger<FileReplaceStagingCleanupWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (environment.IsEnvironment("Testing"))
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken);
                await using var scope = scopes.CreateAsyncScope();
                var files = scope.ServiceProvider.GetRequiredService<FileService>();
                var cleaned = await files.CleanupExpiredReplaceStagingAsync(stoppingToken);
                if (cleaned > 0)
                {
                    logger.LogInformation("Cleaned {Count} expired file-replace staging object(s)", cleaned);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "File-replace staging cleanup cycle failed");
            }
        }
    }
}
