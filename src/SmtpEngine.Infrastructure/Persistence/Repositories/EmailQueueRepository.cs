using Microsoft.EntityFrameworkCore;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Infrastructure.Persistence.Repositories;

public sealed class EmailQueueRepository : IEmailQueue
{
    private readonly SmtpEngineDbContext _db;

    public EmailQueueRepository(SmtpEngineDbContext db)
    {
        _db = db;
    }

    public async Task EnqueueAsync(EmailMessage message, Guid smtpConfigurationId, int maxRetries = 3, CancellationToken ct = default)
    {
        var existing = await _db.EmailQueue.FirstOrDefaultAsync(q => q.EmailMessageId == message.Id, ct);
        if (existing != null)
            return;

        var queueItem = new EmailQueueItem
        {
            OwnerUserId = message.OwnerUserId,
            EmailMessageId = message.Id,
            SmtpConfigurationId = smtpConfigurationId,
            Status = QueueItemStatus.Pending,
            MaxRetries = maxRetries,
            NextAttemptAtUtc = DateTime.UtcNow
        };

        _db.EmailQueue.Add(queueItem);
        await _db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<EmailQueueItem>> ClaimBatchAsync(
        string workerId,
        int batchSize,
        TimeSpan lockDuration,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var candidates = await _db.EmailQueue
            .Include(q => q.EmailMessage)
                .ThenInclude(m => m!.Recipients)
            .Include(q => q.EmailMessage)
                .ThenInclude(m => m!.Attachments)
            .Where(q =>
                (q.Status == QueueItemStatus.Pending || q.Status == QueueItemStatus.RetryScheduled ||
                 (q.Status == QueueItemStatus.Processing && q.LockedUntilUtc != null && q.LockedUntilUtc < now))
                && q.NextAttemptAtUtc <= now)
            .OrderBy(q => q.NextAttemptAtUtc)
            .Take(batchSize)
            .ToListAsync(ct);

        var claimed = new List<EmailQueueItem>();
        foreach (var item in candidates)
        {
            var expectedVersion = item.VersionToken;
            var newVersion = Guid.NewGuid();
            var lockUntil = now.Add(lockDuration);

            // Atomic database-level claim using optimistic concurrency token (safe across multiple instances/processes)
            int updated = await _db.EmailQueue
                .Where(q => q.Id == item.Id && q.VersionToken == expectedVersion)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(q => q.Status, QueueItemStatus.Processing)
                    .SetProperty(q => q.LockedByWorkerId, workerId)
                    .SetProperty(q => q.LockedUntilUtc, lockUntil)
                    .SetProperty(q => q.VersionToken, newVersion)
                    .SetProperty(q => q.UpdatedAtUtc, now), ct);

            if (updated == 1)
            {
                item.Status = QueueItemStatus.Processing;
                item.LockedByWorkerId = workerId;
                item.LockedUntilUtc = lockUntil;
                item.VersionToken = newVersion;
                item.UpdatedAtUtc = now;
                _db.Entry(item).State = EntityState.Detached;
                claimed.Add(item);
            }
            else
            {
                _db.Entry(item).State = EntityState.Detached;
            }
        }

        return claimed;
    }

    public async Task<bool> MarkCompletedAsync(Guid queueItemId, string workerId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var newVersion = Guid.NewGuid();
        int updated = await _db.EmailQueue
            .Where(q => q.Id == queueItemId && q.LockedByWorkerId == workerId && q.Status == QueueItemStatus.Processing)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(q => q.Status, QueueItemStatus.Completed)
                .SetProperty(q => q.LockedByWorkerId, (string?)null)
                .SetProperty(q => q.LockedUntilUtc, (DateTime?)null)
                .SetProperty(q => q.VersionToken, newVersion)
                .SetProperty(q => q.UpdatedAtUtc, now), ct);

        return updated == 1;
    }

    public async Task<bool> ScheduleRetryAsync(Guid queueItemId, string workerId, DateTime nextAttemptAtUtc, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var newVersion = Guid.NewGuid();
        int updated = await _db.EmailQueue
            .Where(q => q.Id == queueItemId && q.LockedByWorkerId == workerId && q.Status == QueueItemStatus.Processing)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(q => q.RetryCount, q => q.RetryCount + 1)
                .SetProperty(q => q.Status, QueueItemStatus.RetryScheduled)
                .SetProperty(q => q.NextAttemptAtUtc, nextAttemptAtUtc)
                .SetProperty(q => q.LockedByWorkerId, (string?)null)
                .SetProperty(q => q.LockedUntilUtc, (DateTime?)null)
                .SetProperty(q => q.VersionToken, newVersion)
                .SetProperty(q => q.UpdatedAtUtc, now), ct);

        return updated == 1;
    }

    public async Task<bool> MoveToDeadLetterAsync(Guid queueItemId, string workerId, DeadLetterMessage deadLetter, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var newVersion = Guid.NewGuid();

        if (_db.Database.IsRelational())
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            int updated = await _db.EmailQueue
                .Where(q => q.Id == queueItemId && q.LockedByWorkerId == workerId && q.Status == QueueItemStatus.Processing)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(q => q.Status, QueueItemStatus.DeadLettered)
                    .SetProperty(q => q.LockedByWorkerId, (string?)null)
                    .SetProperty(q => q.LockedUntilUtc, (DateTime?)null)
                    .SetProperty(q => q.VersionToken, newVersion)
                    .SetProperty(q => q.UpdatedAtUtc, now), ct);

            if (updated != 1)
            {
                await tx.RollbackAsync(ct);
                return false;
            }

            _db.DeadLetterMessages.Add(deadLetter);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }

        int nonRelUpdated = await _db.EmailQueue
            .Where(q => q.Id == queueItemId && q.LockedByWorkerId == workerId && q.Status == QueueItemStatus.Processing)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(q => q.Status, QueueItemStatus.DeadLettered)
                .SetProperty(q => q.LockedByWorkerId, (string?)null)
                .SetProperty(q => q.LockedUntilUtc, (DateTime?)null)
                .SetProperty(q => q.VersionToken, newVersion)
                .SetProperty(q => q.UpdatedAtUtc, now), ct);

        if (nonRelUpdated != 1)
            return false;

        _db.DeadLetterMessages.Add(deadLetter);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> ReleaseClaimAsync(Guid queueItemId, string workerId, DateTime? nextAttemptAtUtc = null, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var newVersion = Guid.NewGuid();
        var nextAt = nextAttemptAtUtc ?? now;
        int updated = await _db.EmailQueue
            .Where(q => q.Id == queueItemId && q.LockedByWorkerId == workerId && q.Status == QueueItemStatus.Processing)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(q => q.Status, QueueItemStatus.Pending)
                .SetProperty(q => q.NextAttemptAtUtc, nextAt)
                .SetProperty(q => q.LockedByWorkerId, (string?)null)
                .SetProperty(q => q.LockedUntilUtc, (DateTime?)null)
                .SetProperty(q => q.VersionToken, newVersion)
                .SetProperty(q => q.UpdatedAtUtc, now), ct);

        return updated == 1;
    }

    public async Task<bool> RenewLeaseAsync(Guid queueItemId, string workerId, TimeSpan extension, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var newLockUntil = now.Add(extension);
        int updated = await _db.EmailQueue
            .Where(q => q.Id == queueItemId && q.LockedByWorkerId == workerId && q.Status == QueueItemStatus.Processing)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(q => q.LockedUntilUtc, newLockUntil)
                .SetProperty(q => q.UpdatedAtUtc, now), ct);

        return updated == 1;
    }

    public async Task<bool> ManualRetryAsync(Guid emailMessageId, CancellationToken ct = default)
    {
        var item = await _db.EmailQueue.FirstOrDefaultAsync(q => q.EmailMessageId == emailMessageId, ct);
        if (item == null) return false;

        // Only eligible terminal/retryable states may be manually retried
        if (item.Status is QueueItemStatus.Completed or QueueItemStatus.Processing)
            return false;

        var message = await _db.EmailMessages.FirstOrDefaultAsync(m => m.Id == emailMessageId, ct);
        if (message == null || message.Status == EmailDeliveryStatus.AcceptedByServer)
            return false;

        item.Status = QueueItemStatus.Pending;
        item.NextAttemptAtUtc = DateTime.UtcNow;
        item.LockedByWorkerId = null;
        item.LockedUntilUtc = null;
        item.VersionToken = Guid.NewGuid();
        item.UpdatedAtUtc = DateTime.UtcNow;

        var dlq = await _db.DeadLetterMessages
            .Where(d => d.EmailMessageId == emailMessageId && d.RequeuedAtUtc == null)
            .OrderByDescending(d => d.MovedToDeadLetterAtUtc)
            .FirstOrDefaultAsync(ct);

        if (dlq != null)
        {
            dlq.RequeuedAtUtc = DateTime.UtcNow;
        }

        if (message.Status != EmailDeliveryStatus.PartiallyAccepted)
        {
            message.Status = EmailDeliveryStatus.Queued;
        }
        message.UpdatedAtUtc = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> CancelAsync(Guid emailMessageId, CancellationToken ct = default)
    {
        var item = await _db.EmailQueue.FirstOrDefaultAsync(q => q.EmailMessageId == emailMessageId, ct);
        if (item == null || item.Status is QueueItemStatus.Completed or QueueItemStatus.Processing)
            return false;

        item.Status = QueueItemStatus.Cancelled;
        item.VersionToken = Guid.NewGuid();
        item.UpdatedAtUtc = DateTime.UtcNow;

        var message = await _db.EmailMessages.FirstOrDefaultAsync(m => m.Id == emailMessageId, ct);
        if (message != null)
        {
            message.Status = EmailDeliveryStatus.Failed;
            message.UpdatedAtUtc = DateTime.UtcNow;
        }

        await _db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<EmailQueueItem>> GetQueueItemsAsync(QueueItemStatus? status = null, Guid? ownerUserId = null, int take = 100, CancellationToken ct = default)
    {
        var query = _db.EmailQueue.AsQueryable();
        if (status.HasValue)
            query = query.Where(q => q.Status == status.Value);
        if (ownerUserId.HasValue)
            query = query.Where(q => q.OwnerUserId == ownerUserId.Value);

        return await query.OrderByDescending(q => q.CreatedAtUtc).Take(take).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DeadLetterMessage>> GetDeadLetterMessagesAsync(Guid? ownerUserId = null, int take = 100, CancellationToken ct = default)
    {
        var query = _db.DeadLetterMessages
            .Include(d => d.EmailMessage)
            .AsQueryable();

        if (ownerUserId.HasValue)
            query = query.Where(d => d.OwnerUserId == ownerUserId.Value);

        return await query
            .OrderByDescending(d => d.MovedToDeadLetterAtUtc)
            .Take(take)
            .ToListAsync(ct);
    }
}
