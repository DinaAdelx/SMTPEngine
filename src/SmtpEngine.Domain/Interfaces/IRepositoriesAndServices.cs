using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Models;

namespace SmtpEngine.Domain.Interfaces;

public interface ISmtpConfigurationRepository
{
    Task<SmtpConfiguration?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<SmtpConfiguration?> GetDefaultAsync(CancellationToken ct = default);
    Task<IReadOnlyList<SmtpConfiguration>> GetAllAsync(CancellationToken ct = default);
    Task<SmtpConfiguration> AddAsync(SmtpConfiguration config, CancellationToken ct = default);
    Task UpdateAsync(SmtpConfiguration config, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IEmailDeliveryRepository
{
    Task<EmailMessage?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<EmailMessage?> GetByIdempotencyKeyAsync(string idempotencyKey, CancellationToken ct = default);
    Task AddMessageAsync(EmailMessage message, CancellationToken ct = default);
    Task UpdateMessageAsync(EmailMessage message, CancellationToken ct = default);
    Task AddAttemptAsync(EmailDeliveryAttempt attempt, CancellationToken ct = default);
    Task AddAuditLogAsync(EmailAuditLog log, CancellationToken ct = default);
    Task<IReadOnlyList<EmailDeliveryAttempt>> QueryAttemptsAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        Guid? configurationId,
        EmailDeliveryStatus? status,
        string? recipient,
        int take = 100,
        CancellationToken ct = default);
}

public interface IEmailQueue
{
    Task EnqueueAsync(EmailMessage message, Guid smtpConfigurationId, int maxRetries = 3, CancellationToken ct = default);
    Task<IReadOnlyList<EmailQueueItem>> ClaimBatchAsync(string workerId, int batchSize, TimeSpan lockDuration, CancellationToken ct = default);
    Task<bool> MarkCompletedAsync(Guid queueItemId, string workerId, CancellationToken ct = default);
    Task<bool> ScheduleRetryAsync(Guid queueItemId, string workerId, DateTime nextAttemptAtUtc, CancellationToken ct = default);
    Task<bool> MoveToDeadLetterAsync(Guid queueItemId, string workerId, DeadLetterMessage deadLetter, CancellationToken ct = default);
    Task<bool> ReleaseClaimAsync(Guid queueItemId, string workerId, DateTime? nextAttemptAtUtc = null, CancellationToken ct = default);
    Task<bool> RenewLeaseAsync(Guid queueItemId, string workerId, TimeSpan extension, CancellationToken ct = default);
    Task<bool> ManualRetryAsync(Guid emailMessageId, CancellationToken ct = default);
    Task<bool> CancelAsync(Guid emailMessageId, CancellationToken ct = default);
    Task<IReadOnlyList<EmailQueueItem>> GetQueueItemsAsync(QueueItemStatus? status = null, Guid? ownerUserId = null, int take = 100, CancellationToken ct = default);
    Task<IReadOnlyList<DeadLetterMessage>> GetDeadLetterMessagesAsync(Guid? ownerUserId = null, int take = 100, CancellationToken ct = default);
}

public interface IEmailDeliveryService
{
    Task<EmailMessage> SendEmailAsync(EmailMessage message, bool queueForBackground = false, CancellationToken ct = default);
    Task<IReadOnlyList<EmailMessage>> SendBulkAsync(IEnumerable<EmailMessage> messages, bool queueForBackground = true, CancellationToken ct = default);
    Task<SmtpValidationResult> ValidateSmtpConfigurationAsync(Guid configurationId, CancellationToken ct = default);
    Task<EmailMessage?> GetDeliveryStatusAsync(Guid messageId, CancellationToken ct = default);
}
