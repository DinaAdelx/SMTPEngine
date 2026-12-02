using Microsoft.EntityFrameworkCore;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Infrastructure.Persistence.Repositories;

public sealed class EmailDeliveryRepository : IEmailDeliveryRepository
{
    private readonly SmtpEngineDbContext _db;

    public EmailDeliveryRepository(SmtpEngineDbContext db)
    {
        _db = db;
    }

    public Task<EmailMessage?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        _db.EmailMessages
            .Include(m => m.Recipients)
            .Include(m => m.Attachments)
            .Include(m => m.DeliveryAttempts.OrderBy(a => a.AttemptNumber))
            .FirstOrDefaultAsync(m => m.Id == id, ct);

    public Task<EmailMessage?> GetByIdempotencyKeyAsync(string idempotencyKey, CancellationToken ct = default) =>
        _db.EmailMessages
            .Include(m => m.Recipients)
            .Include(m => m.DeliveryAttempts)
            .FirstOrDefaultAsync(m => m.IdempotencyKey == idempotencyKey, ct);

    public async Task AddMessageAsync(EmailMessage message, CancellationToken ct = default)
    {
        _db.EmailMessages.Add(message);
        await _db.SaveChangesAsync(ct);
    }

    public async Task UpdateMessageAsync(EmailMessage message, CancellationToken ct = default)
    {
        message.UpdatedAtUtc = DateTime.UtcNow;
        if (_db.Entry(message).State == EntityState.Detached)
        {
            _db.EmailMessages.Update(message);
        }
        await _db.SaveChangesAsync(ct);
    }

    public async Task AddAttemptAsync(EmailDeliveryAttempt attempt, CancellationToken ct = default)
    {
        _db.EmailDeliveryAttempts.Add(attempt);
        await _db.SaveChangesAsync(ct);
    }

    public async Task AddAuditLogAsync(EmailAuditLog log, CancellationToken ct = default)
    {
        _db.EmailAuditLogs.Add(log);
        await _db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<EmailDeliveryAttempt>> QueryAttemptsAsync(
        DateTime? fromUtc,
        DateTime? toUtc,
        Guid? configurationId,
        EmailDeliveryStatus? status,
        string? recipient,
        int take = 100,
        CancellationToken ct = default)
    {
        var query = _db.EmailDeliveryAttempts
            .Include(a => a.EmailMessage)
                .ThenInclude(m => m!.Recipients)
            .AsQueryable();

        if (fromUtc.HasValue)
            query = query.Where(a => a.StartedAtUtc >= fromUtc.Value);
        if (toUtc.HasValue)
            query = query.Where(a => a.StartedAtUtc <= toUtc.Value);
        if (configurationId.HasValue)
            query = query.Where(a => a.SmtpConfigurationId == configurationId.Value);
        if (status.HasValue)
            query = query.Where(a => a.Outcome == status.Value);
        if (!string.IsNullOrWhiteSpace(recipient))
            query = query.Where(a => a.EmailMessage != null && a.EmailMessage.Recipients.Any(r => r.Address.Contains(recipient)));

        return await query
            .OrderByDescending(a => a.StartedAtUtc)
            .Take(take)
            .ToListAsync(ct);
    }
}
