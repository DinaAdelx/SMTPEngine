using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Application.Policies;

public sealed class ExponentialBackoffRetryPolicy : IRetryPolicy
{
    public TimeSpan BaseDelay { get; }
    public TimeSpan MaxDelay { get; }

    public ExponentialBackoffRetryPolicy(TimeSpan? baseDelay = null, TimeSpan? maxDelay = null)
    {
        BaseDelay = baseDelay ?? TimeSpan.FromSeconds(5);
        MaxDelay = maxDelay ?? TimeSpan.FromMinutes(15);
    }

    public bool ShouldRetry(SmtpErrorCategory category, int currentRetryCount, int maxRetries)
    {
        if (currentRetryCount >= maxRetries)
            return false;

        // Only Transient (4xx) and pre-DATA Network errors are eligible for automatic retry.
        // Permanent (5xx), Authentication (535), Configuration, and UnknownOutcome (post-DATA drop)
        // must NEVER be automatically retried.
        return category is SmtpErrorCategory.Transient or SmtpErrorCategory.Network;
    }

    public TimeSpan CalculateDelay(int retryCount)
    {
        var exponent = Math.Min(retryCount, 10);
        var delayMs = BaseDelay.TotalMilliseconds * Math.Pow(2, exponent);
        var cappedMs = Math.Min(delayMs, MaxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(cappedMs);
    }
}
