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
        var leaseDuration = lockDuration ?? TimeSpan.FromMinutes(2);
        var items = await _queue.ClaimBatchAsync(workerId, batchSize, leaseDuration, ct);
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

            using var renewalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var renewalTask = RunLeaseRenewalLoopAsync(item.Id, workerId, leaseDuration, renewalCts.Token);

            try
            {
                var attemptNumber = item.RetryCount + 1;
                var result = await _deliveryService.ExecuteDeliveryAttemptAsync(message, config, attemptNumber, ct);

                if (result.Outcome == EmailDeliveryStatus.AcceptedByServer)
                {
                    await _queue.MarkCompletedAsync(item.Id, workerId, ct);
                }
                else if (result.Outcome == EmailDeliveryStatus.PartiallyAccepted)
                {
                    // Retry ONLY if any remaining unaccepted recipients had a transient/network error
                    var hasRetryableRecipients = result.RecipientResults.Any(r =>
                        !r.Accepted && r.ErrorCategory is SmtpErrorCategory.Transient or SmtpErrorCategory.Network);

                    if (hasRetryableRecipients && _retryPolicy.ShouldRetry(SmtpErrorCategory.Transient, item.RetryCount, item.MaxRetries))
                    {
                        var delay = _retryPolicy.CalculateDelay(item.RetryCount);
                        var nextAttemptAt = DateTime.UtcNow.Add(delay);
                        _logger.LogWarning(
                            "Partial acceptance for message {MessageId} (attempt {Attempt}/{MaxRetries}): retrying remaining transient recipients at {NextAttempt}.",
                            message.Id, attemptNumber, item.MaxRetries + 1, nextAttemptAt);
                        await _queue.ScheduleRetryAsync(item.Id, workerId, nextAttemptAt, ct);
                    }
                    else
                    {
                        await MoveToDlqAsync(
                            item,
                            workerId,
                            message,
                            "Partially accepted: remaining recipients failed permanently or retries exhausted.",
                            SmtpErrorCategory.Permanent,
                            result.ResponseCode,
                            result.ResponseMessage,
                            ct);
                    }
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
                        CancellationToken.None);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await _queue.ReleaseClaimAsync(item.Id, workerId, ct: CancellationToken.None);
            }
            finally
            {
                renewalCts.Cancel();
                try { await renewalTask; } catch { /* expected on cancellation */ }
            }
        }

        return items.Count;
    }

    private async Task RunLeaseRenewalLoopAsync(Guid queueItemId, string workerId, TimeSpan leaseDuration, CancellationToken ct)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Max(50, leaseDuration.TotalMilliseconds / 3.0));
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(interval, ct);
            await _queue.RenewLeaseAsync(queueItemId, workerId, leaseDuration, ct);
        }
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

        if (message.Status is not (EmailDeliveryStatus.UnknownOutcome or EmailDeliveryStatus.PartiallyAccepted))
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
