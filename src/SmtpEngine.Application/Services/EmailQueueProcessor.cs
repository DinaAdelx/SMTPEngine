using Microsoft.Extensions.Logging;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Application.Services;

public sealed class EmailQueueProcessor
{
    private readonly IEmailQueue _queue;
    private readonly ISmtpConfigurationRepository _configRepo;
    private readonly IEmailDeliveryRepository _deliveryRepo;
    private readonly EmailDeliveryService _deliveryService;
    private readonly IRetryPolicy _retryPolicy;
    private readonly ILogger<EmailQueueProcessor> _logger;

    public EmailQueueProcessor(
        IEmailQueue queue,
        ISmtpConfigurationRepository configRepo,
        IEmailDeliveryRepository deliveryRepo,
        EmailDeliveryService deliveryService,
        IRetryPolicy retryPolicy,
        ILogger<EmailQueueProcessor> logger)
    {
        _queue = queue;
        _configRepo = configRepo;
        _deliveryRepo = deliveryRepo;
        _deliveryService = deliveryService;
        _retryPolicy = retryPolicy;
        _logger = logger;
    }

    public async Task<int> ProcessBatchAsync(
        string workerId,
        int batchSize = 10,
        TimeSpan? lockDuration = null,
        CancellationToken ct = default)
    {
        var items = await _queue.ClaimBatchAsync(workerId, batchSize, lockDuration ?? TimeSpan.FromMinutes(2), ct);
        if (items.Count == 0)
            return 0;

        foreach (var item in items)
        {
            if (ct.IsCancellationRequested)
            {
                await _queue.ReleaseClaimAsync(item.Id, workerId, ct: CancellationToken.None);
                continue;
            }

            var message = item.EmailMessage ?? await _deliveryRepo.GetByIdAsync(item.EmailMessageId, ct);
            if (message == null)
            {
                await _queue.MarkCompletedAsync(item.Id, workerId, ct);
                continue;
            }

            if (message.Status == EmailDeliveryStatus.AcceptedByServer)
            {
                _logger.LogInformation("Message {MessageId} already accepted by server; marking queue item {QueueItemId} completed.", message.Id, item.Id);
                await _queue.MarkCompletedAsync(item.Id, workerId, ct);
                continue;
            }

            var config = await _configRepo.GetByIdAsync(item.SmtpConfigurationId, ct);
            if (config == null || !config.IsEnabled)
            {
                await MoveToDlqAsync(item, workerId, message, "SMTP configuration missing or disabled.", SmtpErrorCategory.Configuration, null, null, ct);
                continue;
            }

            try
            {
                var attemptNumber = item.RetryCount + 1;
                var result = await _deliveryService.ExecuteDeliveryAttemptAsync(message, config, attemptNumber, ct);

                if (result.Outcome is EmailDeliveryStatus.AcceptedByServer or EmailDeliveryStatus.PartiallyAccepted)
                {
                    await _queue.MarkCompletedAsync(item.Id, workerId, ct);
                }
                else if (_retryPolicy.ShouldRetry(result.ErrorCategory, item.RetryCount, item.MaxRetries))
                {
                    var delay = _retryPolicy.CalculateDelay(item.RetryCount);
                    var nextAttemptAt = DateTime.UtcNow.Add(delay);
                    _logger.LogWarning(
                        "Transient failure for message {MessageId} (attempt {Attempt}/{MaxRetries}): {Error}. Scheduling retry at {NextAttempt}.",
                        message.Id, attemptNumber, item.MaxRetries + 1, result.ErrorMessage, nextAttemptAt);
                    await _queue.ScheduleRetryAsync(item.Id, workerId, nextAttemptAt, ct);
                }
                else
                {
                    await MoveToDlqAsync(
                        item,
                        workerId,
                        message,
                        result.ErrorMessage ?? "Delivery failed permanently or retries exhausted.",
                        result.ErrorCategory,
                        result.ResponseCode,
                        result.ResponseMessage,
                        ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Safely release claim so another worker can pick it up immediately
                await _queue.ReleaseClaimAsync(item.Id, workerId, ct: CancellationToken.None);
            }
        }

        return items.Count;
    }

    private async Task MoveToDlqAsync(
        EmailQueueItem item,
        string workerId,
        EmailMessage message,
        string reason,
        SmtpErrorCategory category,
        int? code,
        string? responseMessage,
        CancellationToken ct)
    {
        var dlq = new DeadLetterMessage
        {
            EmailMessageId = message.Id,
            SmtpConfigurationId = item.SmtpConfigurationId,
            FailureReason = reason,
            ErrorCategory = category,
            LastSmtpResponseCode = code,
            LastSmtpResponseMessage = responseMessage,
            RetryCount = item.RetryCount,
            MovedToDeadLetterAtUtc = DateTime.UtcNow
        };

        await _queue.MoveToDeadLetterAsync(item.Id, workerId, dlq, ct);

        if (message.Status != EmailDeliveryStatus.UnknownOutcome)
        {
            message.Status = EmailDeliveryStatus.DeadLettered;
            await _deliveryRepo.UpdateMessageAsync(message, ct);
        }

        await _deliveryRepo.AddAuditLogAsync(new EmailAuditLog
        {
            EventType = "EmailMovedToDeadLetter",
            EntityType = nameof(EmailMessage),
            EntityId = message.Id.ToString(),
            Details = $"Moved to DLQ after {item.RetryCount} retries. Category={category}, Reason={reason}"
        }, ct);
    }
}
