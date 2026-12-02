using Microsoft.EntityFrameworkCore;
using SmtpEngine.Application.Validation;

namespace SmtpEngine.Infrastructure.Persistence.Repositories;

/// <summary>
/// Database-backed sliding-window rate limiter that coordinates limits across multiple API/Worker instances.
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
        var cutoff = DateTime.UtcNow.AddMinutes(-1);
        int recentCount = await _db.EmailMessages
            .CountAsync(m => m.SmtpConfigurationId == configurationId && m.CreatedAtUtc >= cutoff, ct);

        if (recentCount >= _maxRequestsPerMinute)
        {
            throw new InvalidOperationException(
                $"Shared rate limit exceeded ({_maxRequestsPerMinute} emails/min) for configuration {configurationId}.");
        }
    }
}
