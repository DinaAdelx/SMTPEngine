using SmtpEngine.Domain.Enums;

namespace SmtpEngine.Domain.Entities;

public class EmailDeliveryAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EmailMessageId { get; set; }
    public Guid SmtpConfigurationId { get; set; }
    public int AttemptNumber { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
    public long DurationMs { get; set; }
    public EmailDeliveryStatus Outcome { get; set; }
    public SmtpErrorCategory ErrorCategory { get; set; } = SmtpErrorCategory.None;
    public int? SmtpResponseCode { get; set; }
    public string? SmtpResponseMessage { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ProtocolTranscript { get; set; }

    public EmailMessage? EmailMessage { get; set; }
}

public class EmailQueueItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerUserId { get; set; }
    public Guid EmailMessageId { get; set; }
    public Guid SmtpConfigurationId { get; set; }
    public QueueItemStatus Status { get; set; } = QueueItemStatus.Pending;
    public int RetryCount { get; set; }
    public int MaxRetries { get; set; } = 3;
    public DateTime NextAttemptAtUtc { get; set; } = DateTime.UtcNow;
    public string? LockedByWorkerId { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    public Guid VersionToken { get; set; } = Guid.NewGuid();
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public EmailMessage? EmailMessage { get; set; }
}

public class DeadLetterMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerUserId { get; set; }
    public Guid EmailMessageId { get; set; }
    public Guid SmtpConfigurationId { get; set; }
    public string FailureReason { get; set; } = string.Empty;
    public SmtpErrorCategory ErrorCategory { get; set; }
    public int? LastSmtpResponseCode { get; set; }
    public string? LastSmtpResponseMessage { get; set; }
    public int RetryCount { get; set; }
    public DateTime MovedToDeadLetterAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? RequeuedAtUtc { get; set; }

    public EmailMessage? EmailMessage { get; set; }
}

public class EmailAuditLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string EventType { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public string EntityId { get; set; } = string.Empty;
    public string Actor { get; set; } = "System";
    public string Details { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class RateLimitBucket
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SmtpConfigurationId { get; set; }
    public DateTime WindowMinuteUtc { get; set; }
    public int RequestCount { get; set; }
}
