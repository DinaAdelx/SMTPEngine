using Microsoft.EntityFrameworkCore;
using SmtpEngine.Application.Validation;
using SmtpEngine.Domain.Entities;

namespace SmtpEngine.Infrastructure.Persistence.Repositories;

/// <summary>
/// Atomic, database-backed rate limiter using a per-configuration, per-minute bucket
/// with conditional atomic increments so concurrent instances cannot bypass the limit.
/// </summary>
public sealed class DatabaseRateLimiter : IRateLimiter
{
    private readonly SmtpEngineDbContext _db;
    private readonly int _maxRequestsPerMinute;

    public DatabaseRateLimiter(SmtpEngineDbContext db, int maxRequestsPerMinute = 1000)
    {
        _db = db;
        _maxRequestsPerMinute = maxRequestsPerMinute;
    }

    public async Task EnsureWithinLimitAsync(Guid configurationId, CancellationToken ct = default)
    {
        if (_maxRequestsPerMinute <= 0)
        {
            throw new InvalidOperationException(
                $"Shared rate limit exceeded ({_maxRequestsPerMinute} emails/min) for configuration {configurationId}.");
        }

        var now = DateTime.UtcNow;
        var windowMinute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);

        for (int attempt = 0; attempt < 3; attempt++)
        {
            int incremented = await _db.RateLimitBuckets
                .Where(b => b.SmtpConfigurationId == configurationId
                         && b.WindowMinuteUtc == windowMinute
                         && b.RequestCount < _maxRequestsPerMinute)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.RequestCount, b => b.RequestCount + 1), ct);

            if (incremented == 1)
                return;

            bool exists = await _db.RateLimitBuckets
                .AnyAsync(b => b.SmtpConfigurationId == configurationId && b.WindowMinuteUtc == windowMinute, ct);

            if (exists)
            {
                throw new InvalidOperationException(
                    $"Shared rate limit exceeded ({_maxRequestsPerMinute} emails/min) for configuration {configurationId}.");
            }

            try
            {
                _db.RateLimitBuckets.Add(new RateLimitBucket
                {
                    SmtpConfigurationId = configurationId,
                    WindowMinuteUtc = windowMinute,
                    RequestCount = 1
                });
                await _db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateException)
            {
                // Another instance/worker inserted the bucket concurrently; retry the atomic increment
                foreach (var entry in _db.ChangeTracker.Entries<RateLimitBucket>().ToList())
                    entry.State = EntityState.Detached;
            }
        }

        throw new InvalidOperationException(
            $"Shared rate limit exceeded ({_maxRequestsPerMinute} emails/min) for configuration {configurationId}.");
    }
}
