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
        int processedCount = 0;

        // Claim 1 item at a time immediately before processing so no item sits idle in a batch losing its lease.
        for (int i = 0; i < batchSize && !ct.IsCancellationRequested; i++)
        {
            var claimed = await _queue.ClaimBatchAsync(workerId, batchSize: 1, leaseDuration, ct);
            if (claimed.Count == 0)
                break;

            processedCount += 1;
            var item = claimed[0];

            var message = item.EmailMessage ?? await _deliveryRepo.GetByIdAsync(item.EmailMessageId, ct);
            if (message == null)
            {
                await EnsureTransitionAsync(
                    await _queue.MarkCompletedAsync(item.Id, workerId, ct),
                    "MarkCompleted", item.Id, item.EmailMessageId, workerId, ct);
                continue;
            }

            if (message.Status == EmailDeliveryStatus.AcceptedByServer)
            {
                _logger.LogInformation("Message {MessageId} already accepted by server; marking queue item {QueueItemId} completed.", message.Id, item.Id);
                await EnsureTransitionAsync(
                    await _queue.MarkCompletedAsync(item.Id, workerId, ct),
                    "MarkCompleted", item.Id, message.Id, workerId, ct);
                continue;
            }

            if (message.Status == EmailDeliveryStatus.UnknownOutcome)
            {
                await MoveToDlqAsync(
                    item, workerId, message,
                    "Previously persisted UnknownOutcome; requires manual review.",
                    SmtpErrorCategory.UnknownOutcome, message.LastSmtpResponseCode, message.LastSmtpResponseMessage,
                    CancellationToken.None);
                continue;
            }

            var config = await _configRepo.GetByIdAsync(item.SmtpConfigurationId, ct);
            if (config == null || !config.IsEnabled)
            {
                await MoveToDlqAsync(item, workerId, message, "SMTP configuration missing or disabled.", SmtpErrorCategory.Configuration, null, null, ct);
                continue;
            }

            using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var leaseLost = false;
            var renewalTask = RunLeaseRenewalLoopAsync(
                item.Id, workerId, leaseDuration,
                onLeaseLost: () =>
                {
                    leaseLost = true;
                    itemCts.Cancel();
                },
                itemCts.Token);

            try
            {
                var attemptNumber = item.RetryCount + 1;
                var result = await _deliveryService.ExecuteDeliveryAttemptAsync(message, config, attemptNumber, itemCts.Token);

                if (leaseLost)
                {
                    _logger.LogWarning("Worker {WorkerId} lost lease ownership for queue item {QueueItemId}; aborting state transition.", workerId, item.Id);
                    continue;
                }

                if (result.Outcome == EmailDeliveryStatus.AcceptedByServer)
                {
                    await EnsureTransitionAsync(
                        await _queue.MarkCompletedAsync(item.Id, workerId, CancellationToken.None),
                        "MarkCompleted", item.Id, message.Id, workerId, CancellationToken.None);
                }
                else if (result.Outcome == EmailDeliveryStatus.PartiallyAccepted)
                {
                    var hasRetryableRecipients = result.RecipientResults.Any(r =>
                        !r.Accepted && r.ErrorCategory is SmtpErrorCategory.Transient or SmtpErrorCategory.Network);

                    if (hasRetryableRecipients && _retryPolicy.ShouldRetry(SmtpErrorCategory.Transient, item.RetryCount, item.MaxRetries))
                    {
                        var delay = _retryPolicy.CalculateDelay(item.RetryCount);
                        var nextAttemptAt = DateTime.UtcNow.Add(delay);
                        _logger.LogWarning(
                            "Partial acceptance for message {MessageId} (attempt {Attempt}/{MaxRetries}): retrying remaining transient recipients at {NextAttempt}.",
                            message.Id, attemptNumber, item.MaxRetries + 1, nextAttemptAt);

                        await EnsureTransitionAsync(
                            await _queue.ScheduleRetryAsync(item.Id, workerId, nextAttemptAt, CancellationToken.None),
                            "ScheduleRetry", item.Id, message.Id, workerId, CancellationToken.None);
                    }
                    else
                    {
                        await MoveToDlqAsync(
                            item, workerId, message,
                            "Partially accepted: remaining recipients failed permanently or retries exhausted.",
                            SmtpErrorCategory.Permanent, result.ResponseCode, result.ResponseMessage,
                            CancellationToken.None);
                    }
                }
                else if (_retryPolicy.ShouldRetry(result.ErrorCategory, item.RetryCount, item.MaxRetries))
                {
                    var delay = _retryPolicy.CalculateDelay(item.RetryCount);
                    var nextAttemptAt = DateTime.UtcNow.Add(delay);
                    _logger.LogWarning(
                        "Transient failure for message {MessageId} (attempt {Attempt}/{MaxRetries}): {Error}. Scheduling retry at {NextAttempt}.",
                        message.Id, attemptNumber, item.MaxRetries + 1, result.ErrorMessage, nextAttemptAt);

                    await EnsureTransitionAsync(
                        await _queue.ScheduleRetryAsync(item.Id, workerId, nextAttemptAt, CancellationToken.None),
                        "ScheduleRetry", item.Id, message.Id, workerId, CancellationToken.None);
                }
                else
                {
                    await MoveToDlqAsync(
                        item, workerId, message,
                        result.ErrorMessage ?? "Delivery failed permanently or retries exhausted.",
                        result.ErrorCategory, result.ResponseCode, result.ResponseMessage,
                        CancellationToken.None);
                }
            }
            catch (OperationCanceledException) when (itemCts.IsCancellationRequested)
            {
                if (leaseLost)
                {
                    _logger.LogWarning("Aborted processing queue item {QueueItemId} because worker {WorkerId} lost lease ownership.", item.Id, workerId);
                }
                else if (message.Status != EmailDeliveryStatus.UnknownOutcome)
                {
                    await EnsureTransitionAsync(
                        await _queue.ReleaseClaimAsync(item.Id, workerId, ct: CancellationToken.None),
                        "ReleaseClaim", item.Id, message.Id, workerId, CancellationToken.None);
                }
            }
            finally
            {
                itemCts.Cancel();
                try { await renewalTask; } catch { /* expected on cancellation */ }
            }
        }

        return processedCount;
    }

    private async Task RunLeaseRenewalLoopAsync(
        Guid queueItemId,
        string workerId,
        TimeSpan leaseDuration,
        Action onLeaseLost,
        CancellationToken ct)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Max(50, leaseDuration.TotalMilliseconds / 3.0));
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(interval, ct);
            bool renewed = await _queue.RenewLeaseAsync(queueItemId, workerId, leaseDuration, ct);
            if (!renewed)
            {
                _logger.LogWarning("Lease renewal failed for queue item {QueueItemId} (worker {WorkerId}). Ownership lost.", queueItemId, workerId);
                onLeaseLost();
                break;
            }
        }
    }

    private async Task EnsureTransitionAsync(
        bool succeeded,
        string operation,
        Guid queueItemId,
        Guid messageId,
        string workerId,
        CancellationToken ct)
    {
        if (succeeded) return;

        _logger.LogError(
            "Queue state transition '{Operation}' failed for queue item {QueueItemId} (message {MessageId}, worker {WorkerId}). Worker may have lost ownership.",
            operation, queueItemId, messageId, workerId);

        await _deliveryRepo.AddAuditLogAsync(new EmailAuditLog
        {
            EventType = "QueueStateTransitionFailed",
            EntityType = nameof(EmailQueueItem),
            EntityId = queueItemId.ToString(),
            Actor = workerId,
            Details = $"Transition '{operation}' failed for message {messageId}."
        }, ct);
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
            OwnerUserId = message.OwnerUserId,
            EmailMessageId = message.Id,
            SmtpConfigurationId = item.SmtpConfigurationId,
            FailureReason = reason,
            ErrorCategory = category,
            LastSmtpResponseCode = code,
            LastSmtpResponseMessage = responseMessage,
            RetryCount = item.RetryCount,
            MovedToDeadLetterAtUtc = DateTime.UtcNow
        };

        bool moved = await _queue.MoveToDeadLetterAsync(item.Id, workerId, dlq, ct);
        if (!moved)
        {
            await EnsureTransitionAsync(false, "MoveToDeadLetter", item.Id, message.Id, workerId, ct);
            return;
        }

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
