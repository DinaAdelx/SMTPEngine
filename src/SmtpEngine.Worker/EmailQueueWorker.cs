using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmtpEngine.Application.Services;

namespace SmtpEngine.Worker;

public sealed class EmailQueueWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<EmailQueueWorker> _logger;
    private readonly string _workerId = $"worker-{Environment.MachineName}-{Guid.NewGuid().ToString("N")[..8]}";
    private readonly int _batchSize;
    private readonly TimeSpan _pollInterval;

    public EmailQueueWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<EmailQueueWorker> logger,
        int batchSize = 10,
        TimeSpan? pollInterval = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _batchSize = batchSize;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("EmailQueueWorker {WorkerId} started (batchSize={BatchSize}).", _workerId, _batchSize);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<EmailQueueProcessor>();
                var processed = await processor.ProcessBatchAsync(_workerId, _batchSize, ct: stoppingToken);

                if (processed == 0)
                {
                    await Task.Delay(_pollInterval, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in EmailQueueWorker {WorkerId} loop.", _workerId);
                await Task.Delay(_pollInterval, stoppingToken);
            }
        }

        _logger.LogInformation("EmailQueueWorker {WorkerId} stopped.", _workerId);
    }
}
