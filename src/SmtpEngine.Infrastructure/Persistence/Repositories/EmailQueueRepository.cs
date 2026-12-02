using Microsoft.EntityFrameworkCore;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Infrastructure.Persistence.Repositories;

public sealed class EmailQueueRepository : IEmailQueue
{
    private static readonly SemaphoreSlim ClaimGate = new(1, 1);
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
        await ClaimGate.WaitAsync(ct);
        try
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
                item.Status = QueueItemStatus.Processing;
                item.LockedByWorkerId = workerId;
                item.LockedUntilUtc = now.Add(lockDuration);
                item.VersionToken = Guid.NewGuid();
                item.UpdatedAtUtc = now;

                try
                {
                    await _db.SaveChangesAsync(ct);
                    claimed.Add(item);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Another worker claimed this item concurrently; skip it safely.
                    _db.Entry(item).State = EntityState.Detached;
                }
            }

            return claimed;
        }
        finally
        {
            ClaimGate.Release();
        }
    }

    public async Task MarkCompletedAsync(Guid queueItemId, CancellationToken ct = default)
    {
        var item = await _db.EmailQueue.FirstOrDefaultAsync(q => q.Id == queueItemId, ct);
        if (item == null) return;

        item.Status = QueueItemStatus.Completed;
        item.LockedByWorkerId = null;
        item.LockedUntilUtc = null;
        item.VersionToken = Guid.NewGuid();
        item.UpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    public async Task ScheduleRetryAsync(Guid queueItemId, DateTime nextAttemptAtUtc, CancellationToken ct = default)
    {
        var item = await _db.EmailQueue.FirstOrDefaultAsync(q => q.Id == queueItemId, ct);
        if (item == null) return;

        item.RetryCount += 1;
        item.Status = QueueItemStatus.RetryScheduled;
        item.NextAttemptAtUtc = nextAttemptAtUtc;
        item.LockedByWorkerId = null;
        item.LockedUntilUtc = null;
        item.VersionToken = Guid.NewGuid();
        item.UpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    public async Task MoveToDeadLetterAsync(Guid queueItemId, DeadLetterMessage deadLetter, CancellationToken ct = default)
    {
        var item = await _db.EmailQueue.FirstOrDefaultAsync(q => q.Id == queueItemId, ct);
        if (item != null)
        {
            item.Status = QueueItemStatus.DeadLettered;
            item.LockedByWorkerId = null;
            item.LockedUntilUtc = null;
            item.VersionToken = Guid.NewGuid();
            item.UpdatedAtUtc = DateTime.UtcNow;
        }

        _db.DeadLetterMessages.Add(deadLetter);
        await _db.SaveChangesAsync(ct);
    }

    public async Task<bool> ManualRetryAsync(Guid emailMessageId, CancellationToken ct = default)
    {
        var item = await _db.EmailQueue.FirstOrDefaultAsync(q => q.EmailMessageId == emailMessageId, ct);
        if (item == null) return false;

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

        var message = await _db.EmailMessages.FirstOrDefaultAsync(m => m.Id == emailMessageId, ct);
        if (message != null)
        {
            message.Status = EmailDeliveryStatus.Queued;
            message.UpdatedAtUtc = DateTime.UtcNow;
        }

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

    public async Task<IReadOnlyList<EmailQueueItem>> GetQueueItemsAsync(QueueItemStatus? status = null, int take = 100, CancellationToken ct = default)
    {
        var query = _db.EmailQueue.AsQueryable();
        if (status.HasValue)
            query = query.Where(q => q.Status == status.Value);

        return await query.OrderByDescending(q => q.CreatedAtUtc).Take(take).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DeadLetterMessage>> GetDeadLetterMessagesAsync(int take = 100, CancellationToken ct = default) =>
        await _db.DeadLetterMessages
            .Include(d => d.EmailMessage)
            .OrderByDescending(d => d.MovedToDeadLetterAtUtc)
            .Take(take)
            .ToListAsync(ct);
}
